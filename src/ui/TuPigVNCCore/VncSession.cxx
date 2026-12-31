/*
 * TuPigVNC · 原生核心会话实现（阶段 1）
 */

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#ifdef _WIN32
#include <winsock2.h>
#else
#include <sys/select.h>
#include <sys/time.h>
#include <cerrno>
#endif

#include <algorithm>
#include <cctype>
#include <chrono>
#include <cstring>
#include <list>
#include <memory>
#include <stdexcept>
#include <thread>
#include <utility>
#include <vector>

#include <core/LogWriter.h>
#include <core/Rect.h>
#include <core/string.h>

#include <rdr/FdInStream.h>
#include <rdr/FdOutStream.h>
#include <rdr/InStream.h>
#include <rdr/OutStream.h>

#include <rfb/CMsgWriter.h>
#include <rfb/clipboardTypes.h>
#include <rfb/fenceTypes.h>
#include <rfb/Exception.h>
#include <rfb/PixelBuffer.h>
#include <rfb/PixelFormat.h>
#include <rfb/ScreenSet.h>
#include <rfb/Security.h>
#ifdef HAVE_GNUTLS
#include <rfb/CSecurityTLS.h>
#endif

#include <network/Socket.h>
#include <network/TcpSocket.h>

#include "../vncviewer/AudioOutput.h"

#include "VncSession.h"

static core::LogWriter vlog("VncSession");

/* 固定像素格式：32bpp，小端内存布局 B,G,R,X。 */
static const rfb::PixelFormat fixedPF(32, 24, false, true,
                                      255, 255, 255,
                                      16, 8, 0);

/* 事件循环等待网络可读的超时（微秒）。同时用作停止请求的轮询间隔。 */
static const int pollTimeoutUsec = 100 * 1000;

/* 输入/操作队列上限。1000 个事件已经远超一个人能产生的速率，
   到这里只说明事件循环卡住了，再攒没有意义。 */
static const size_t kMaxQueuedEvents = 1000;

/* 凭据缓冲大小（用户名/密码）。 */
static const size_t credentialBufSize = 512;

/* 名字是否在本核心编译进去的安全类型里（逗号分隔串，大小写不敏感）。
   不用迭代器：Security.h 只前向声明 EnumListParameter，迭代器类型不完整。 */
static bool containsSecurityName(const std::string& name)
{
  const std::string all = rfb::SecurityClient::secTypes.getDefaultStr();
  size_t start = 0;
  while (start <= all.size()) {
    size_t comma = all.find(',', start);
    if (comma == std::string::npos)
      comma = all.size();
    if (comma - start == name.size() &&
        strncasecmp(all.c_str() + start, name.c_str(), name.size()) == 0)
      return true;
    start = comma + 1;
  }
  return false;
}

VncSession::VncSession(const VncCallbacks* cb)
{
  if (cb != nullptr)
    cb_ = *cb;
  else
    std::memset(&cb_, 0, sizeof(cb_));

  /* 与旧版 CConn 保持一致的服务器能力协商。 */
  supportsLocalCursor = true;
  supportsCursorPosition = true;
  supportsDesktopResize = true;
  supportsLEDState = true;
}

VncSession::~VncSession()
{
  /* 析构函数默认 noexcept，里面任何一次抛出都会 std::terminate。
     requestStop() 内部会 join 事件循环线程，而 join() 是可抛的
     （std::system_error：并发 join、系统资源错误等），必须在这里兜住。
     就算停不下来也要继续往下走，把能释放的资源释放掉。 */
  try {
    requestStop();
  } catch (...) {
  }

  /* 建连线程（connectTo / listenAndAccept）全程持有 connectMutex_。
     requestStop() 已经把 stop_ 置位——非阻塞 connect 每 100ms 检查一次，
     accept 的 select 也是带超时轮询，两边都会尽快以错误返回并清掉
     sock_。这里抢到锁就说明它已经退出了，之后才敢动 sock_ / 内存。
     不抢的话，delete s 之后建连线程还在读 s->sock_、&s->stop_。 */
  {
    std::unique_lock<std::mutex> connectLock(connectMutex_, std::defer_lock);
    if (!connectLock.try_lock()) {
      /* 建连还没退（getaddrinfo 卡 DNS、或对端地址列表很长）。
         只能等——但至少留个日志，别让「关窗口后卡住」无从排查。 */
      vlog.info("Waiting for in-flight connect to abort before destroying session");
      connectLock.lock();
    }
  }

  /* 在流仍然有效时释放协议对象（reader/writer/framebuffer）。 */
  try {
    rfb::CConnection::close();
  } catch (...) {
    /* 析构里绝不外抛 */
  }

  internalFb_ = nullptr;  /* 已由 close() 释放 */

  /* 音频后端必须在事件循环完全停下后再释放：waveOutReset 会等
     所有回调返回，早释放会有回调打到已释放对象上。 */
  delete audio_;
  audio_ = nullptr;

  if (sock_ != nullptr) {
    try {
      sock_->shutdownWrite();
    } catch (...) {
    }
    delete sock_;
    sock_ = nullptr;
  }
}

//////////////////////////// 连接 / 事件循环 ////////////////////////////

bool VncSession::connectTo(const char* host, int port, std::string* error)
{
  if (host == nullptr || *host == '\0' || port <= 0 || port > 65535) {
    if (error != nullptr)
      *error = "invalid host or port";
    return false;
  }

  /* 事件循环还在跑时替换 sock_：runLoop 正拿同一个指针
     select()/getFd()，这里 delete 掉就是明确的 use-after-free。
     重连必须先用 vnc_stop 停掉旧循环再 connect。 */
  if (loopStarted_.load()) {
    if (error != nullptr)
      *error = "session is already running; stop it before reconnecting";
    return false;
  }

  /* 整个建连过程（含 &stop_ 的生命周期）都在 connectMutex_ 下：
     另一个线程 vnc_destroy 时，析构函数会先抢这把锁，等这里退出去
     再释放内存。不持锁的话 sock_ 是「先 delete 后 new」，中间窗口
     里析构看到的就是一个半死的对象。

     ⚠ 锁必须在 try **之外**：异常路径的 catch 里还要 delete sock_、
     写 error、打日志，全是 this 的成员。锁若声明在 try 块内部，
     抛出时先析构解锁、再进 catch，析构线程正好卡在这个缝里把对象
     整个释放掉，catch 随后就是在释放后的内存上干活（UAF）。

     「函数入口 → 拿到锁」这一段本身没有保护（裸指针 C ABI 的老问题），
     由上层 VncInterop 的 Pin/Unpin 引用计数兜住：调用方进原生前必须
     Pin，Dispose 会等在途计数归零。纯 C 调用方需要自己保证这个
     生命周期，不能并发 destroy 同一个句柄。 */
  std::lock_guard<std::mutex> connectLock(connectMutex_);

  try {
    network::initSockets();

    /* 重复 connect（重连逻辑写岔、先 connect 再 listen）时，
       旧 socket 会被直接覆盖，TCP fd 就漏了。先清掉。 */
    if (sock_ != nullptr) {
      try {
        sock_->shutdownRead();
        sock_->shutdownWrite();
      } catch (...) {
      }
      delete sock_;
      sock_ = nullptr;
    }

    /* 传入停止标志：TCP 建连走非阻塞模式，取消按钮立刻生效。
       不传的话对端不可达时这里会阻塞二十几秒，期间
       vnc_request_stop 拿不到 socket（sock_ 还没赋值），界面卡死。
       停止标志的清零仍由 startLoop() 负责（复用句柄重连时）：
       这里不能清，否则「connect 前用户已取消」会被吞掉。 */
    auto* tcp = new network::TcpSocket(host, port, &stop_);
    /* TCP 保活：检测半开连接（网络闪断、NAT 超时）。 */
    tcp->enableKeepAlive(true);
    sock_ = tcp;

    host_ = host;
    port_ = port;

    setServerName(host_.c_str());
    setStreams(&sock_->inStream(), &sock_->outStream());
    resetFrameSamples();
    initialiseProtocol();

    vlog.info("Connected to %s:%d", host_.c_str(), port_);
    return true;
  } catch (std::exception& e) {
    /* 不变量（#39，可判定）：用户主动取消连接时，报给界面的必须是
       明确的「已取消」，不能是底层错误码。

       为什么：TcpSocket::connect 在停止标志置位时故意返回 WSAEINTR
       （见 TcpSocket.cxx「循环因停止标志退出」注释），它被包装成异常
       抛上来。之前这里原样透传，界面就显示「连接失败（10004）」——
       用户点了取消却看到一条像是网络故障的错误，误以为出问题。
       现在按停止标志区分：置位就是取消，未置位才是真失败。 */
    const bool cancelled = stop_.load();
    if (error != nullptr)
      *error = cancelled ? "CANCELLED" : e.what();
    if (cancelled)
      vlog.info("Connect to %s:%d cancelled by user", host, port);
    else
      vlog.error("Failed to connect to %s:%d: %s", host, port, e.what());
    if (sock_ != nullptr) {
      delete sock_;
      sock_ = nullptr;
    }
    return false;
  } catch (...) {
    /* 非 std::exception 的异常（SEH 等）也要留下痕迹，
       否则排查「连不上但没有任何原因」时完全无从下手。 */
    vlog.error("Failed to connect to %s:%d: unknown exception", host, port);
    if (error != nullptr)
      *error = "unknown error";
    if (sock_ != nullptr) {
      delete sock_;
      sock_ = nullptr;
    }
    return false;
  }
}

bool VncSession::listenAndAccept(int port, int acceptTimeoutMs, std::string* error)
{
  if (port <= 0 || port > 65535) {
    if (error != nullptr) *error = "invalid port";
    return false;
  }

  /* 同 connectTo：循环运行期间替换 sock_ 会和 runLoop 抢同一个指针，
     是 use-after-free。要换连接先停旧循环。 */
  if (loopStarted_.load()) {
    if (error != nullptr)
      *error = "session is already running; stop it before listening again";
    return false;
  }

  /* 监听套接字用 RAII 管理：无论异常还是正常返回都不会漏。
     createTcpListeners 可能创建多个（IPv4/IPv6），全部要释放。 */
  std::list<network::SocketListener*> listeners;
  network::Socket* accepted = nullptr;

  auto cleanupListeners = [&listeners]() {
    for (network::SocketListener* listener : listeners)
      delete listener;
    listeners.clear();
  };

  /* 同 connectTo：整个等待/接受过程都在 connectMutex_ 下，
     析构会等这里退出去再释放内存。锁同样必须在 try 之外——
     catch 里的清理全是对 this 成员的访问。 */
  std::lock_guard<std::mutex> connectLock(connectMutex_);

  try {
    network::initSockets();

    /* 只监听回环：反向连接通常来自本机隧道或可信网络，
       绑 0.0.0.0 会把机器暴露在公网上，这是原版没有的安全隐患。 */
    network::createTcpListeners(&listeners, "127.0.0.1", port);
    if (listeners.empty()) {
      if (error != nullptr) *error = "无法绑定监听端口";
      return false;
    }

    vlog.info("Listening for reverse connection on port %d", port);

    /* 关键：SocketListener::accept() 是**阻塞**的（底层 ::accept 没有
       非阻塞标志），不能直接调，否则会永远卡住、取消也退不出来。
       这里用 select 带超时先等可读，再 accept，才能响应停止请求。 */
    const auto deadline = acceptTimeoutMs > 0
        ? std::chrono::steady_clock::now() + std::chrono::milliseconds(acceptTimeoutMs)
        : std::chrono::steady_clock::time_point::max();

    while (!stop_.load() && std::chrono::steady_clock::now() < deadline) {
      fd_set rfds;
      FD_ZERO(&rfds);
      int maxFd = -1;
      for (network::SocketListener* listener : listeners) {
        const int fd = listener->getFd();
        if (fd < 0)
          continue;
        FD_SET(fd, &rfds);
        if (fd > maxFd) maxFd = fd;
      }
      if (maxFd < 0) break;

      /* 100ms 超时：既能及时响应取消，又不会空转烧 CPU。 */
      struct timeval timeout;
      timeout.tv_sec = 0;
      timeout.tv_usec = 100 * 1000;

      const int ready = ::select(maxFd + 1, &rfds, nullptr, nullptr, &timeout);
      if (ready < 0) {
        /* 被信号打断是正常的，继续等；真正的错误才退出。
           Windows 的 select 失败不设置 CRT errno，要查 WSAGetLastError()，
           否则 errno 是陈旧值——碰巧等于 EINTR 就会无限空转。 */
#ifdef _WIN32
        if (WSAGetLastError() == WSAEINTR)
          continue;
#else
        if (errno == EINTR)
          continue;
#endif
        if (error != nullptr) *error = "select 等待连接失败";
        cleanupListeners();
        return false;
      }
      if (ready == 0)
        continue;   /* 超时：回到循环顶部检查 stop_ */

      for (network::SocketListener* listener : listeners) {
        const int fd = listener->getFd();
        if (fd < 0 || !FD_ISSET(fd, &rfds))
          continue;
        /* 有连接待接受，此时 accept() 不会阻塞。 */
        accepted = listener->accept();
        if (accepted != nullptr)
          break;
      }
      if (accepted != nullptr)
        break;
    }

    cleanupListeners();

    if (stop_.load()) {
      /* 用户取消：接受到的连接也算无效，一并释放。 */
      if (accepted != nullptr) {
        delete accepted;
        accepted = nullptr;
      }
      if (error != nullptr) *error = "cancelled";
      return false;
    }

    if (accepted == nullptr) {
      if (error != nullptr) *error = "等待反向连接超时";
      return false;
    }

    auto* tcp = dynamic_cast<network::TcpSocket*>(accepted);
    if (tcp != nullptr)
      tcp->enableKeepAlive(true);

    /* 复用同一个 VncSession 先 connect 再 listen（或 listen 两次）时，
       旧的 sock_ 会被这行直接覆盖，fd 和对象全部泄漏。
       和 connectTo 里一样，先关掉再替换。 */
    if (sock_ != nullptr) {
      try {
        sock_->shutdownRead();
        sock_->shutdownWrite();
      } catch (...) {
      }
      delete sock_;
      sock_ = nullptr;
    }
    sock_ = accepted;
    port_ = port;

    setServerName(host_.c_str());
    setStreams(&sock_->inStream(), &sock_->outStream());
    resetFrameSamples();
    initialiseProtocol();

    vlog.info("Accepted reverse connection on port %d", port);
    return true;
  } catch (std::exception& e) {
    cleanupListeners();
    if (error != nullptr) *error = e.what();
    vlog.error("Listen failed on port %d: %s", port, e.what());
    /* accepted 可能已经赋给 sock_，也可能还没（setServerName 之前就抛了）。
       没赋值时 sock_ 是 nullptr，得单独删 accepted，否则 fd 泄漏。 */
    if (sock_ == nullptr && accepted != nullptr) {
      try {
        accepted->shutdownRead();
        accepted->shutdownWrite();
      } catch (...) {
      }
      delete accepted;
    }
    accepted = nullptr;
    if (sock_ != nullptr) {
      delete sock_;
      sock_ = nullptr;
    }
    return false;
  } catch (...) {
    cleanupListeners();
    if (error != nullptr) *error = "unknown error";
    vlog.error("Listen failed on port %d: unknown exception", port);
    if (sock_ == nullptr && accepted != nullptr) {
      try {
        accepted->shutdownRead();
        accepted->shutdownWrite();
      } catch (...) {
      }
      delete accepted;
    }
    accepted = nullptr;
    if (sock_ != nullptr) {
      delete sock_;
      sock_ = nullptr;
    }
    return false;
  }
}

bool VncSession::isOnEventLoopThread() const
{
  /* 只读原子 id，绝不碰 loopThread_ 对象本身：runLoop 退出时会 detach()
     它，并发读 std::thread 是标准未定义行为。default id 表示事件循环
     还没起来或已经退出，此时任何线程都不算「在循环上」。 */
  const std::thread::id id = loopThreadId_.load(std::memory_order_relaxed);
  return id != std::thread::id{} && std::this_thread::get_id() == id;
}

void VncSession::markForDeferredDelete()
{
  deferredDelete_.store(true);
}

void VncSession::startLoop()
{
  if (sock_ == nullptr)
    return;

  std::lock_guard<std::mutex> lock(loopMutex_);

  if (loopStarted_.load())
    return;

  /* 上一个循环已经退出（joinable 但已结束）时必须先回收，
     否则新线程赋值给 joinable 的 std::thread 会直接 std::terminate。 */
  if (loopThread_.joinable()) {
    /* 只有线程已经跑完才可能走到这里（loopStarted_ 为 false 说明
       runLoop 已退出）；若还在跑，join 会等它结束，语义也正确。 */
    loopThread_.join();
  }

  stop_.store(false);  /* 复用句柄重连时，清掉上一轮的停止标志 */

  /* 先置 true 再起线程：反过来的话，若新线程瞬间跑完 runLoop
     （socket 已断 → flushOutput 失败 → 立刻退出），runLoop 里的
     store(false) 会先执行，随后这里的 store(true) 把它覆盖成 true，
     之后 connectTo/listenAndAccept 看到 true 拒绝重连，会话卡死。 */
  loopStarted_.store(true);
  try {
    loopThread_ = std::thread([this]() { runLoop(); });
  } catch (...) {
    /* 线程创建失败（资源耗尽等）时把标志回滚，
       否则之后再也无法重试启动，会话永远静默不动。 */
    loopStarted_.store(false);
    throw;
  }
}

void VncSession::requestStop()
{
  signalStop();

  /* 不允许在事件循环线程里 join 自己（例如回调里同步调用 vnc_stop）。
     那种情况下对象销毁必须由调用方延迟到循环退出之后，
     否则 joinable 的 thread 在析构里会触发 std::terminate。

     ⚠ 这个判断必须在拿 loopMutex_ **之前**做，而且必须用原子的
     isOnEventLoopThread()，不能读 loopThread_.get_id()：
       - 放到锁内的话，事件循环线程在回调里调 requestStop 会卡在
         lock_guard 上，而持锁的 UI 线程正阻塞在 join() 等它退出
         ——互锁死锁。
       - loopThread_.get_id() 本身也不安全：runLoop 退出时会 detach()
         这个 std::thread 对象，并发读是标准 UB。 */
  if (isOnEventLoopThread())
    return;

  std::lock_guard<std::mutex> lock(loopMutex_);

  if (!loopThread_.joinable())
    return;

  /* 光靠 stop_ 标志停不下来：事件循环可能正阻塞在 recv()/send() 里，
     那两处看不见停止标志，只能等 TCP keepalive 超时（几十秒）。
     先把 socket 读写都断掉，让阻塞的调用立刻以错误返回。
     两个方向分别关：只关一个，另一个方向的阻塞调用照样卡住。

     ⚠ 访问 sock_ 必须持 connectMutex_：connectTo / listenAndAccept 在
     那把锁下 delete 并替换它，不持锁就是数据竞争（甚至 shutdown 一个
     正在被 delete 的对象）。锁序固定 loopMutex_ → connectMutex_，
     反方向（析构里 requestStop 先返回、再抢 connectMutex_）是顺序的，
     不成环。

     用 try_lock 而不是 lock：建连线程可能正阻塞在 initialiseProtocol()
     的握手 recv 上，而那段代码不受 stop_ 控制。死等它会把「取消连接」
     变成「卡死 UI」。抢不到说明建连正在进行，它自己会检查 stop_
     退出并清理 sock_，这里跳过即可。 */
  {
    std::unique_lock<std::mutex> connectLock(connectMutex_, std::try_to_lock);
    if (connectLock.owns_lock()) {
      if (sock_ != nullptr) {
        try {
          sock_->shutdownRead();
        } catch (...) {
        }
        try {
          sock_->shutdownWrite();
        } catch (...) {
          /* 连接已经断了；继续 join 即可。 */
        }
      }
    }
  }

  loopThread_.join();
}

void VncSession::runLoop()
{
  /* 先登记自己的线程 id，isOnEventLoopThread() 靠它判断调用方是谁。
     必须在循环之前写：vnc_destroy 可能在任何时刻从别的线程问
     「我是不是在事件循环线程上」。 */
  loopThreadId_.store(std::this_thread::get_id(), std::memory_order_relaxed);

  vlog.debug("Event loop started");

  /* 缝迁移第 3 步：循环体已抽成 pumpOnce（单一事实来源）。
     这里保留一条 C++ 自驱路径作为兼容兜底；托管侧（VncLoopDriver）
     用 vnc_pump_once 逐轮驱动同一份 pumpOnce，行为完全一致。 */
  while (!stop_.load()) {
    if (!pumpOnce(pollTimeoutUsec / 1000))
      break;
  }

  resetFrameSamples();
  vlog.debug("Event loop stopped");

  /* 复位标志 + deferred delete reaper 派发，全部收进 loopComplete——
     runLoop 与托管驱动（pumpOnce）两条退出路径共用同一段收尾，不漂移。 */
  loopComplete();
}

void VncSession::loopComplete()
{
  /* 先采样取消代次，再宣布循环已退出（顺序不可颠倒：若先 store
     loopStarted_=false 再读代次，夹在中间的 signalStop 会被漏进「本轮
     旧取消」而被误清）。 */
  const unsigned long long epochAtEntry =
      stopEpoch_.load(std::memory_order_relaxed);

  /* 循环已退出：复位标志，让同一个句柄还能再 start_loop 重连。
     注意这里只能用原子 store，不能去拿 loopMutex_——
     requestStop() 正持着那把锁在 join 本线程，抢锁必然死锁。 */
  loopStarted_.store(false);

  /* 不变量（#84 及补全，可判定）：
     A. 循环退出后、无新取消时，下一次 connectTo 必须能建连——本轮停止
        已被兑现，残留的 stop_=true 在 loopComplete 清掉（否则同对象
        Stop→Connect 时 TcpSocket 把残留当「用户取消」，返回 CANCELLED）。
     B. 取消不得被并发收尾覆盖：任何在 loopComplete 采样代次之后发出的
        signalStop/requestStop（例如取消令牌回调、或析构 ~VncSession 调
        requestStop 依赖 stop_ 保持 true 去打断并发 connectTo），在
        loopComplete 返回后必须仍然是 stop_=true。
     为什么必须带代次条件而不能无条件 store(false)：旧写法先
     loopStarted_.store(false) 再无条件 stop_.store(false)，另一线程
     在窗口内写入的 stop_=true 会被随后的 store(false) 覆盖（原注释③
     「循环不在跑所以不构成竞争」不成立——正是 loopComplete 自己把
     loopStarted_ 写成 false 打开了并发取消的窗口）。加 stopMutex_ 与
     stopEpoch_ 后与 signalStop 互斥且按代次判定：
       - 新取消先拿到锁：stopEpoch_ 已变，这里不清，保留 true；
       - 本临界区先拿到锁：先清完释放，新取消随后写 true，终值仍是 true。
     startLoop/loopPrepare 入口的 store(false) 属「新一轮启动前清残留」
     原有语义（持有 loopMutex_），不在此改动。 */
  {
    std::lock_guard<std::mutex> stopLock(stopMutex_);
    if (stopEpoch_.load(std::memory_order_relaxed) == epochAtEntry)
      stop_.store(false, std::memory_order_relaxed);
  }
  /* 清掉线程 id：之后 isOnEventLoopThread() 从任何线程都应返回 false。
     必须在可能 delete this 之前做。 */
  loopThreadId_.store(std::thread::id{}, std::memory_order_relaxed);

  /* deferred delete 的 reaper 派发：claim 必须
     在退出循环的线程上同步做，赢家起一次性 reaper 抢 loopMutex_ join 后
     delete。托管驱动路径（pumpOnce 循环）退出时同样走 loopComplete，
     这段对两条路径等价。 */
  if (deferredDelete_.load() && claimDestroy()) {
    try {
      std::thread([this]() { this->finishDeferredDelete(); }).detach();
    } catch (...) {
      vlog.error("Failed to spawn reaper thread; session will be leaked");
    }
  }
}

void VncSession::finishDeferredDelete()
{
  /* 走到这里的线程已经通过 claimDestroy() 拿到所有权，直接收尾。
     join 必须在 loopMutex_ 下做：requestStop() 也持同一把锁 join，
     两者不能并发操作 loopThread_ 对象。此刻事件循环线程已经返回，
     join 会立即完成。
     缝迁移第 4 步：托管驱动路径（pumpOnce 循环）下 loopThread_ 从未
     被赋值、joinable()==false，join 直接跳过——reaper 退化为纯
     delete，行为正确（循环已在驱动线程退出、标志已在 loopComplete
     复位，没有需要等待的线程）。C++ 内部线程路径保留原语义。 */
  {
    std::lock_guard<std::mutex> lock(loopMutex_);
    if (loopThread_.joinable())
      loopThread_.join();
  }

  /* delete 必须在锁外：loopMutex_ 是 this 的成员，持锁析构它就是 UB。 */
  delete this;
}

bool VncSession::loopPrepare()
{
  if (sock_ == nullptr)
    return false;

  std::lock_guard<std::mutex> lock(loopMutex_);

  if (loopStarted_.load())
    return false;

  if (loopThread_.joinable())
    loopThread_.join();

  stop_.store(false);
  loopStarted_.store(true);
  return true;
}

bool VncSession::pumpOnce(int timeoutMs)
{
  /* 缝迁移第 4 步：托管驱动线程在此登记自己的 id。loopPrepare 在
     调用方线程（UI）上跑，登记不了驱动线程；首次 pumpOnce 必然在
     驱动线程上，store 覆盖也无所谓（值相同）——幂等。
     不登记的后果：isOnEventLoopThread() 在托管路径下恒 false，
     「回调线程里 vnc_destroy」会走非循环分支直接 delete this，
     而本线程还在这段栈上跑 pumpOnce——use-after-free。 */
  loopThreadId_.store(std::this_thread::get_id(), std::memory_order_relaxed);

  /* 1) 执行排队的输入/操作。 */
  if (!drainInput())
    return false;

  if (stop_.load())
    return false;

  /* 2) 冲刷出站数据。 */
  if (!flushOutput())
    return false;

  /* 静默对端也必须触发超时：每轮检查，不依赖网络消息。 */
  checkAppleChannelTimeout();

  /* 3) 等待网络可读（带超时，兼作停止轮询）。 */
  int fd = sock_->getFd();

#ifndef _WIN32
  if (fd < 0 || fd >= FD_SETSIZE) {
    std::this_thread::sleep_for(std::chrono::microseconds(timeoutMs * 1000));
    if (stop_.load())
      return false;
    return processNetwork();
  }
#endif

  fd_set rfds;
  FD_ZERO(&rfds);
  FD_SET(static_cast<decltype(fd)>(fd), &rfds);

  struct timeval tv;
  tv.tv_sec = 0;
  tv.tv_usec = timeoutMs * 1000;

  int n = select(fd + 1, &rfds, nullptr, nullptr, &tv);

  if (stop_.load())
    return false;

  if (n < 0) {
#ifdef _WIN32
    if (WSAGetLastError() == WSAEINTR)
      return true;
#else
    if (errno == EINTR)
      return true;
#endif
    /* ⚠ 这里必须保持英文。这条消息不只用来显示——托管侧
       ReconnectPolicy.IsRetryable 靠关键词（timeout / end of stream 等）
       判断「该不该自动重连」。翻成中文会让它匹配不到，退化成兜底逻辑。
       用户看到的中文由展示层 RfbErrorText.Localize 统一负责。 */
    reportError("select() failed", 1);
    return false;
  }

  if (n == 0)
    return true;

  /* 4) 处理所有当前可用的消息。 */
  return processNetwork();
}

bool VncSession::drainInput()
{
  std::deque<std::function<void()>> local;

  {
    std::lock_guard<std::mutex> lock(queueMutex_);
    local.swap(queue_);
  }

  for (auto& fn : local) {
    if (stop_.load())
      break;
    try {
      fn();
    } catch (std::exception& e) {
      reportError(e.what(), 1);
      return false;
    } catch (...) {
      reportError("input dispatch failed", 1);
      return false;
    }
  }

  return true;
}

bool VncSession::flushOutput() noexcept
{
  try {
    if (sock_->outStream().hasBufferedData())
      sock_->outStream().flush();
    return true;
  } catch (std::exception& e) {
    reportError(e.what(), 1);
  } catch (...) {
    reportError("failed to flush output", 1);
  }
  return false;
}

bool VncSession::processNetwork()
{
  while (!stop_.load()) {
    bool again = false;

    try {
      again = processMsg();
    } catch (rdr::end_of_stream& e) {
      reportError(e.what(), 1);
      return false;
    } catch (rfb::auth_cancelled&) {
      reportError("Authentication cancelled", 1);
      return false;
    } catch (rfb::auth_error& e) {
      reportError(e.what(), 1);
      return false;
    } catch (std::exception& e) {
      reportError(e.what(), 1);
      return false;
    } catch (...) {
      reportError("unknown protocol error", 1);
      return false;
    }

    if (!again)
      break;
  }

  return true;
}

bool VncSession::enqueue(std::function<void()> fn)
{
  /* 修复（双子代理审查 C++-#6，2026-12-29）：只查队列满不查停止态，
     循环已停（会话未销毁）时入队返回 true，调用方以为发出去了，
     实际没有任何线程会处理——图片/键鼠静默丢失。
     不变量（可判定）：stop_ 置位后 enqueue 必须返回 false，
     调用方据此走「未发出」回退路径。 */
  if (stop_.load(std::memory_order_relaxed))
    return false;
  {
    std::lock_guard<std::mutex> lock(queueMutex_);
    /* 事件循环卡住（正阻塞在 recv/send 里）时，持续发送的键鼠事件会
       无限堆积。设上限，满了直接丢弃——积压到这个程度数据已经没意义，
       继续攒只会把内存吃光。 */
    if (queue_.size() >= kMaxQueuedEvents) {
      /* 丢弃必须有计数（#79）：静默丢弃会让「滚轮滚两圈只动一点」
         这类问题查不出原因——发送方以为发出去了，其实被扔在门口。
         计数只记不打印，诊断时统一输出。 */
      droppedQueuedEvents_.fetch_add(1, std::memory_order_relaxed);
      return false;
    }
    queue_.push_back(std::move(fn));
    /* 行车记录仪：入队总数 + 队列深度峰值（缝迁移第 1 步基线）。 */
    abi_.enqueueTotal.fetch_add(1, std::memory_order_relaxed);
    unsigned abiCur = (unsigned)queue_.size();
    unsigned abiPrev = abi_.queuePeak.load(std::memory_order_relaxed);
    while (abiCur > abiPrev &&
           !abi_.queuePeak.compare_exchange_weak(abiPrev, abiCur,
               std::memory_order_relaxed)) {
    }
  }
  return true;
}

/* ============ ABI 行车记录仪（缝迁移第 1 步） ============ */

unsigned VncSession::abiSlot(const char* name)
{
  std::lock_guard<std::mutex> lock(abiMutex_);
  for (unsigned i = 0; i < abiNames_.size(); i++)
    if (abiNames_[i] == name) return i;
  if (abiNames_.size() >= AbiCounters::kMaxNames)
    return AbiCounters::kMaxNames - 1;   /* 超限归并到最后一槽（诊断降级，不崩） */
  abiNames_.push_back(name);
  return (unsigned)(abiNames_.size() - 1);
}

void VncSession::abiCall(const char* name)
{
  /* 修复（双子代理审查 C++-#4，2026-12-29）：abiSlot 里 push_back 可能
     抛 bad_alloc（分配失败）、lock 可能抛 system_error——异常一旦穿出
     abiGuard（它本身在多数 ABI 入口的 try **之外**）就越过「C ABI 不抛」
     的承诺，MSVC 下跨语言边界直接 terminate。
     不变量：打点失败只允许损失计数精度，绝不允许改变调用方可见行为
     ——所以这里整体吞异常（与 abiGuard 的注释承诺一致）。 */
  try {
    abi_.calls[abiSlot(name)].fetch_add(1, std::memory_order_relaxed);
  } catch (...) {
  }
}

void VncSession::abiCallbackFired(bool threw)
{
  abi_.callbackFired.fetch_add(1, std::memory_order_relaxed);
  if (threw)
    abi_.callbackThrew.fetch_add(1, std::memory_order_relaxed);
}

std::string VncSession::abiSnapshot() const
{
  std::string out = "ABI[";
  {
    std::lock_guard<std::mutex> lock(abiMutex_);
    for (unsigned i = 0; i < abiNames_.size(); i++) {
      if (i) out += " ";
      out += abiNames_[i] + "=" +
             std::to_string(abi_.calls[i].load(std::memory_order_relaxed));
    }
  }
  out += "] callbackFired=" +
         std::to_string(abi_.callbackFired.load(std::memory_order_relaxed)) +
         " threw=" +
         std::to_string(abi_.callbackThrew.load(std::memory_order_relaxed)) +
         " enqueueTotal=" +
         std::to_string(abi_.enqueueTotal.load(std::memory_order_relaxed)) +
         " queuePeak=" +
         std::to_string(abi_.queuePeak.load(std::memory_order_relaxed));
  return out;
}

void VncSession::reportError(const std::string& msg, int fatal)
{
  vlog.error("%s", msg.c_str());
  if (cb_.on_error == nullptr)
    return;

  /* 回调绝不能让异常穿透内部线程（那会触发 std::terminate）。 */
  try {
    cb_.on_error(cb_.ud, msg.c_str(), fatal);
  } catch (...) {
  }
}

template <typename Fn>
bool VncSession::safeCallback(const char* name, Fn&& fn)
{
  /* 托管侧回调（Dispatcher.Invoke 被取消、OutOfMemory 等）随时可能抛异常。
     异常一旦穿透 C++ 栈，/EHsc 下栈上对象不会析构，协议状态和 rdr/rfb
     对象全部泄漏；没被接住就直接 std::terminate 整个进程。
     所有回调都必须经过这里。 */
  abiCallbackFired(false);
  try {
    fn();
    return true;
  } catch (const std::exception& e) {
    vlog.error("%s callback threw: %s", name, e.what());
  } catch (...) {
    vlog.error("%s callback threw an unknown exception", name);
  }
  abi_.callbackThrew.fetch_add(1, std::memory_order_relaxed);
  return false;
}

//////////////////////////// 帧缓冲 ////////////////////////////

void VncSession::setFramebuffer(uint8_t* data, int width, int height,
                                int stride)
{
  std::lock_guard<std::mutex> lock(fbMutex_);
  fb_ = data;
  fbWidth_ = width;
  fbHeight_ = height;
  fbStride_ = stride;
}

void VncSession::copyToExternal()
{
  /* 活 12 打点：**必须在锁外取时刻**——锁内取会与拷贝本身抢 fbMutex_，
     数字会失真（规格里写明的坑）。这里在函数入口取、返回前加，中间
     的 lock_guard 作用域不受影响。 */
  const auto copyStart = std::chrono::steady_clock::now();
  struct CopyTimer {
    unsigned long long& counter;
    std::chrono::steady_clock::time_point start;
    ~CopyTimer() {
      // 累加到**本帧增量**（非累计），由帧末统一发布进快照。
      counter += static_cast<unsigned long long>(
          std::chrono::duration_cast<std::chrono::microseconds>(
              std::chrono::steady_clock::now() - start).count());
    }
  } copyTimer{frameCopyUs_, copyStart};

  std::lock_guard<std::mutex> lock(fbMutex_);

  if (internalFb_ == nullptr)
    return;

  // 发布独立快照，UI 不读取仍在解码的缓冲。
  // 上限必须和 ManagedPixelBuffer 的 16384×16384 一致：核心允许的
  // 合法桌面，快照就不能拒绝，否则 8192×8192 以上的多屏拼接会在
  // 第一帧抛异常被判致命断连（握手成功、画面永远不来）。
  const int sw = internalFb_->width();
  const int sh = internalFb_->height();
  constexpr int kMaxSnapshotSide = 16384;
  if (sw <= 0 || sh <= 0 || sw > kMaxSnapshotSide || sh > kMaxSnapshotSide)
    /* 这条消息会经 reportError 直出 UI（「显示失败：」前缀），
       必须中文。⚠ 同时它被 ReconnectPolicy 的 permanent 判据匹配
       （「超出支持」）——超尺寸重连还是超尺寸，重试没有意义。
       改文案时两边必须同步改，否则重连判据失配。 */
    throw std::runtime_error(
        core::format("远程桌面尺寸 %dx%d 超出本程序支持的 %dx%d 上限",
                     sw, sh, kMaxSnapshotSide, kMaxSnapshotSide));
  int sourceStride = 0;
  const uint8_t* pixels = internalFb_->getBuffer(internalFb_->getRect(), &sourceStride);
  /* 不变量（活 13，可判定）：**快照占用的内存必须与实际尺寸匹配**。
     设 snapshot_ 的 capacity 为 C、当前需要的字节数为 B = sw*sh*4，则
     在每次 copyToExternal 结束时必须有 C == B —— 尺寸变化后立刻按
     新尺寸重新分配，不留多余容量。

     为什么需要这条：`std::vector::resize` 变小时**只改 size，不改
     capacity，内存不归还**。用户把窗口从最大化（4K，33MB）拖小到
     1080p（8MB）时，那 33MB 会一直占着；上限 kMaxSnapshotSide 允许
     16384×16384×4 = 1GB，极端多屏切换后可能长期占住上 GB。

     反例（不加这条会踩的）：8K 双屏 7680×2160（66MB）→ 1080p 单屏，
     66MB 永不释放，直到会话销毁。连/断场景测不出来（每次 new 会话），
     只有**同一会话内分辨率变化**才暴露。 */
  const size_t snapshotBytes = static_cast<size_t>(sw) * sh * 4;
  const bool snapshotResized = (snapshot_.size() != snapshotBytes ||
                                snapshotWidth_ != sw || snapshotHeight_ != sh);
  /* 容量必须与所需字节数精确相等（上面不变量的实现）：不等就整块
     换成精确大小的缓冲。判据用 capacity 而不是 size —— size 一直是
     snapshotBytes，看不出实际占用。

     **为什么判「精确相等」而不是常见的 2 倍余量**：这是**会话内已经
     稳定**的缓冲，不是频繁变长的临时缓冲；尺寸变化本身就很少发生，
     重新分配只一次，不值得为它留余量。留 2 倍余量的代价是
     「2560×1440 → 1920×1080」这种最常见的窗口缩小场景仍会白占 7MB
     （实测：14MB 挂着，理论只需 7MB）。放大方向同理：每个新尺寸只有
     第一帧从零分配一次，之后 capacity == snapshotBytes 走同一分支，
     不会再反复分配。

     `vector<>.swap` 而不是 `shrink_to_fit()`：后者是**非强制请求**，
     标准允许实现完全忽略；换编译器/标准库时不能依赖它。 */
  if (snapshot_.capacity() != snapshotBytes) {
    std::vector<uint8_t>().swap(snapshot_);
    snapshot_.resize(snapshotBytes);
  } else {
    snapshot_.resize(snapshotBytes);
  }
  snapshotWidth_ = sw;
  snapshotHeight_ = sh;

  /* 尺寸刚建立/变化，或本帧没有脏矩形信息（老路径/异常），
     整帧全量拷一次兜底。之后只拷脏矩形。 */
  if (snapshotResized || dirtyRects_.empty()) {
    for (int row = 0; row < sh; ++row)
      std::memcpy(snapshot_.data() + static_cast<size_t>(row) * sw * 4,
                  pixels + static_cast<size_t>(row) * sourceStride * 4,
                  static_cast<size_t>(sw) * 4);
  } else {
    /* 只搬变化的行段。脏矩形可能越界（远程分辨率刚变、矩形还没
       对齐），先夹到帧内，避免越界读写。 */
    for (const core::Rect& raw : dirtyRects_) {
      const int x0 = std::max(0, raw.tl.x);
      const int y0 = std::max(0, raw.tl.y);
      const int x1 = std::min(sw, raw.br.x);
      const int y1 = std::min(sh, raw.br.y);
      if (x0 >= x1 || y0 >= y1) continue;
      const size_t rowBytes = static_cast<size_t>(x1 - x0) * 4;
      for (int y = y0; y < y1; ++y) {
        std::memcpy(snapshot_.data() +
                        static_cast<size_t>(y) * sw * 4 +
                        static_cast<size_t>(x0) * 4,
                    pixels + static_cast<size_t>(y) * sourceStride * 4 +
                        static_cast<size_t>(x0) * 4,
                    rowBytes);
      }
    }
  }
  if (fb_ == nullptr)
    return;

  int width = std::min(fbWidth_, internalFb_->width());
  int height = std::min(fbHeight_, internalFb_->height());

  if (width <= 0 || height <= 0 || fbStride_ < width * 4)
    return;

  int srcStridePx = 0;
  const uint8_t* src =
      internalFb_->getBuffer(internalFb_->getRect(), &srcStridePx);
  const int srcStrideBytes = srcStridePx * 4;
  const int rowBytes = width * 4;

  if (fbStride_ == rowBytes && srcStrideBytes == rowBytes) {
    std::memcpy(fb_, src, static_cast<size_t>(rowBytes) * height);
    return;
  }

  for (int y = 0; y < height; y++) {
    std::memcpy(fb_ + static_cast<size_t>(y) * fbStride_,
                src + static_cast<size_t>(y) * srcStrideBytes,
                rowBytes);
  }
}

int VncSession::copyFrame(uint8_t* data, size_t capacity, int stride,
                          int* width, int* height)
{
  if (!width || !height) return -1;
  std::lock_guard<std::mutex> lock(fbMutex_);
  *width = snapshotWidth_;
  *height = snapshotHeight_;
  if (snapshot_.empty()) return 1;
  /* 负跨度：stride 参与 size_t 乘法，负数转 size_t 会变成天文数字，
     必须先挡掉。snapshotWidth_ 已在 copyToExternal 里限定
     <= kMaxSnapshotSide（16384），这里的 width*4 不会溢出 int。 */
  if (!data || stride < 0 || stride < snapshotWidth_ * 4) return -1;
  if (static_cast<uint64_t>(stride) * static_cast<uint64_t>(snapshotHeight_) > capacity)
    return -1;
  for (int row = 0; row < snapshotHeight_; ++row)
    std::memcpy(data + static_cast<size_t>(row) * stride,
                snapshot_.data() + static_cast<size_t>(row) * snapshotWidth_ * 4,
                static_cast<size_t>(snapshotWidth_) * 4);
  return 0;
}

int VncSession::copyFrameRect(uint8_t* data, size_t capacity, int destStride,
                              int destX, int destY,
                              int rectX, int rectY, int rectW, int rectH)
{
  if (rectW <= 0 || rectH <= 0) return 1;
  /* 负的目标跨度是非法参数，必须挡在乘法之前——destStride 参与
     容量计算，负数转 size_t 会变成天文数字。 */
  if (destStride < 0) return -1;
  std::lock_guard<std::mutex> lock(fbMutex_);
  if (snapshot_.empty()) return 1;

  /* 全程用 64 位算坐标：C ABI 是公开边界，rectX/rectY/destX/destY
     可能接近 INT_MAX，int 加法会溢出成负数，随后转 size_t 变成
     巨大值，绕过后面的容量校验造成越界写。 */
  const int64_t iw = snapshotWidth_;
  const int64_t ih = snapshotHeight_;
  const int64_t rx = rectX, ry = rectY, rw = rectW, rh = rectH;

  /* 把请求矩形裁剪到帧范围内；完全在外的部分直接忽略。 */
  const int64_t x0 = std::max<int64_t>(0, rx);
  const int64_t y0 = std::max<int64_t>(0, ry);
  const int64_t x1 = std::min<int64_t>(iw, rx + rw);
  const int64_t y1 = std::min<int64_t>(ih, ry + rh);
  const int64_t w = x1 - x0;
  const int64_t h = y1 - y0;
  if (w <= 0 || h <= 0) return 1;

  /* 目标里的绝对坐标：矩形相对目标左上角偏移 (destX, destY)。 */
  const int64_t dx = static_cast<int64_t>(destX) + (x0 - rx);
  const int64_t dy = static_cast<int64_t>(destY) + (y0 - ry);
  if (dx < 0 || dy < 0) return -1;
  /* 行末像素下标 dx+w 换算成字节必须不超过目标跨度。
     之前写成 dx + w > destStride（像素和字节直接比）是单位错：
     destStride 是字节数，dx/w 是像素数，混比会放过真正越界的写。 */
  if (!data || (dx + w) * 4 > destStride) return -1;
  /* 行数 × 跨度用 64 位乘，再和 capacity 比，杜绝 32 位乘法溢出。 */
  if (static_cast<uint64_t>(dy + h) * static_cast<uint64_t>(destStride) > capacity)
    return -1;

  const size_t srcStride = static_cast<size_t>(snapshotWidth_) * 4;
  for (int64_t row = 0; row < h; ++row)
  {
    const uint8_t* src = snapshot_.data() +
        static_cast<size_t>(y0 + row) * srcStride + static_cast<size_t>(x0) * 4;
    uint8_t* dst = data +
        static_cast<size_t>(dy + row) * static_cast<size_t>(destStride) +
        static_cast<size_t>(dx) * 4;
    std::memcpy(dst, src, static_cast<size_t>(w) * 4);
  }
  return 0;
}

//////////////////////////// 输入 / 操作 ////////////////////////////

void VncSession::sendKey(int systemKeyCode, uint32_t keyCode,
                         uint32_t keySym)
{
  enqueue([this, systemKeyCode, keyCode, keySym]() {
    if (state() == RFBSTATE_NORMAL)
      sendKeyPress(systemKeyCode, keyCode, keySym);
  });
}

void VncSession::sendKeyRelease(int systemKeyCode)
{
  enqueue([this, systemKeyCode]() {
    if (state() == RFBSTATE_NORMAL)
      rfb::CConnection::sendKeyRelease(systemKeyCode);
  });
}

void VncSession::sendPointer(int x, int y, uint16_t buttonmask)
{
  enqueue([this, x, y, buttonmask]() {
    if (state() == RFBSTATE_NORMAL)
      sendPointerEvent(core::Point(x, y), buttonmask);
  });
}

void VncSession::refresh()
{
  enqueue([this]() {
    if (state() == RFBSTATE_NORMAL)
      refreshFramebuffer();
  });
}

void VncSession::requestClipboard()
{
  enqueue([this]() {
    if (state() == RFBSTATE_NORMAL)
      rfb::CConnection::requestClipboard();
  });
}

void VncSession::announceClipboard(int available)
{
  enqueue([this, available]() {
    if (state() == RFBSTATE_NORMAL)
      rfb::CConnection::announceClipboard(available != 0);
  });
}

void VncSession::sendClipboard(const char* text)
{
  std::string value = (text != nullptr) ? text : "";
  enqueue([this, value]() {
    if (state() == RFBSTATE_NORMAL)
      rfb::CConnection::sendClipboardData(value.c_str());
  });
}

bool VncSession::sendAppleImage(const uint8_t* png, uint32_t len)
{
  if (png == nullptr || len == 0)
    return false;
  /* 写 socket 必须在事件循环线程（CMsgWriter 单线程设计），
     UI 线程调用走 enqueue；循环内复查连接状态。

     不变量（#37，可判定）：本函数**绝不阻塞等待事件循环**。
     返回值含义是「已接受入队」，不是「已经写到网络」：
     - 入队前先做长度和签名检查（PNG 魔数），不合格直接返回 false；
     - 长度上限与原生解析上限一致（64 MiB），防止把异常数据塞进队列；
     - 复制入队失败（队列关闭/已满）返回 false；
     - 真正的连接状态检查放在事件循环里，状态不对就丢弃这一帧并记日志。

     为什么不能 future.get()：事件循环若已停止（断线、正在 Stop、队列被清），
     没有任何人会把 promise 置值，调用方在 UI 线程上会**永久卡死**。
     原来那版就是无超时等待，最坏情况整个界面假死。 */
  constexpr uint32_t kMaxAppleImageBytes = 64u * 1024u * 1024u;
  if (len > kMaxAppleImageBytes) {
    vlog.info("Apple image rejected: %u bytes exceeds the 64 MiB cap",
                 (unsigned)len);
    return false;
  }
  /* PNG 魔数：89 50 4E 47 0D 0A 1A 0A。非 PNG 不往队列里塞。 */
  static const uint8_t kPngSignature[8] = {0x89, 0x50, 0x4E, 0x47,
                                           0x0D, 0x0A, 0x1A, 0x0A};
  if (len < sizeof(kPngSignature) ||
      memcmp(png, kPngSignature, sizeof(kPngSignature)) != 0) {
    vlog.info("Apple image rejected: missing PNG signature");
    return false;
  }

  std::vector<uint8_t> payload(png, png + len);
  return enqueue([this, payload = std::move(payload)]() {
    if (state() != RFBSTATE_NORMAL) {
      vlog.info("Apple image dropped: connection is not in NORMAL state");
      return;
    }
    rfb::CConnection::sendAppleImage(payload.data(),
                                     (uint32_t)payload.size());
  });
}

void VncSession::setAppleImageHandler(
  std::function<void(const uint8_t*, size_t)> fn)
{
  /* 回调在事件循环线程触发；底层只是存 std::function，跨线程写有
     竞争——走 enqueue 串行化，保证事件循环看到的 handler 要么是
     旧的要么是新的，不会是写了一半的。 */
  enqueue([this, fn = std::move(fn)]() {
    rfb::CConnection::setAppleImageHandler(std::move(fn));
  });
}

bool VncSession::sendAppleRtf(const uint8_t* rtf, uint32_t len)
{
  /* 与 sendAppleImage 同一套纪律：真正写 socket 必须投到事件循环线程
     （CMsgWriter 单线程设计、无锁），UI 线程直接写会和事件循环正在发的
     帧请求交错，损坏协议流。 */
  if (rtf == nullptr || len == 0)
    return false;
  std::vector<uint8_t> copy(rtf, rtf + len);
  bool queued = enqueue([this, copy = std::move(copy)]() {
    rfb::CConnection::sendAppleRtf(copy.data(), (uint32_t)copy.size());
  });
  return queued;
}

void VncSession::setAppleRtfHandler(
  std::function<void(const uint8_t*, size_t)> fn)
{
  /* 与图片回调同样的理由：跨线程写 handler 要 enqueue 串行化。 */
  enqueue([this, fn = std::move(fn)]() {
    rfb::CConnection::setAppleRtfHandler(std::move(fn));
  });
}

/* 编码 / 压缩 / 质量三个 setter 必须同步执行，不能 enqueue。
 *
 * 为什么：它们只是写 preferredEncoding / compressLevel / qualityLevel
 * 三个成员并置 encodingChange 标志，真正的 SetEncodings 在事件循环
 * 第一次 updateEncodings() 时发出。如果排进队列，第一次 drainInput()
 * 发生在握手之前（此时 state() 还是 PROTOCOL_VERSION），
 * if (state() == RFBSTATE_NORMAL) 守卫为假——设置被静默丢弃，
 * 之后的 SetEncodings 用的还是默认编码，用户改的全不生效。
 *
 * 同步安全：这几个函数不碰 socket，只写成员，不会和事件循环抢 IO。
 * 和 setSharedFlag / setSecurityTypes 的「必须同步」是同一个道理。 */

void VncSession::setAppleHtmlHandler(
  std::function<void(const uint8_t*, size_t)> fn)
{
  /* 与 RTF/图片回调同样的理由：跨线程写 handler 要 enqueue 串行化。 */
  enqueue([this, fn = std::move(fn)]() {
    rfb::CConnection::setAppleHtmlHandler(std::move(fn));
  });
}

void VncSession::setEncoding(int encoding)
{
  setPreferredEncoding(encoding);
}

void VncSession::setCompressLevel(int level)
{
  rfb::CConnection::setCompressLevel(level);
}

void VncSession::setQualityLevel(int level)
{
  rfb::CConnection::setQualityLevel(level);
}

void VncSession::setSharedFlag(bool sharedRequested)
{
  /* 必须同步设置：ClientInit 在 connect 里就已经发出去了，
     排进队列会晚于协议初始化，对本次会话无效。
     参数名不能叫 shared——那会遮蔽 CConnection 的同名成员。 */
  setShared(sharedRequested);
}

int VncSession::setSecurityTypes(const char* types)
{
  /* 同样必须同步：安全类型在 SecurityTypes 消息处理时读取，
     晚于事件循环启动就来不及。 */
  if (types == nullptr)
    return -1;

  std::list<uint32_t> enabled;
  const char* cursor = types;
  while (*cursor != '\0') {
    const char* comma = std::strchr(cursor, ',');
    const size_t length = comma != nullptr
        ? static_cast<size_t>(comma - cursor) : std::strlen(cursor);

    /* 去掉两端空白，和 ListParameter::setParam 的解析保持一致。 */
    size_t begin = 0;
    while (begin < length && std::isspace(static_cast<unsigned char>(cursor[begin])))
      begin++;
    size_t end = length;
    while (end > begin && std::isspace(static_cast<unsigned char>(cursor[end - 1])))
      end--;

    if (end > begin) {
      std::string name(cursor + begin, end - begin);

      /* 必须对照「本核心实际编译进去的枚举表」校验，而不是 secTypeNum。
         secTypeNum 认识所有协议名，但 GnuTLS/Nettle 没编进来时
         对应类型在握手阶段才会抛 "Security type not supported"——
         用户只会看到连不上，不知道为什么。这里提前拒绝，整份失败，
         绝不静默丢掉某一项（否则会出现「以为启用了 VncAuth，
         实际只剩 None」这种降级）。
         枚举表的默认值就是构造时传入的「编译进去的类型」，
         直接用 getDefaultStr() 取逗号分隔串再比对，避免依赖迭代器类型。 */
      if (!containsSecurityName(name))
        return -1;

      enabled.push_back(rfb::secTypeNum(name.c_str()));
    }

    if (comma == nullptr)
      break;
    cursor = comma + 1;
  }

  if (enabled.empty())
    return -1;

  security.SetSecTypes(enabled);
  return 0;
}

std::string VncSession::availableSecurityTypes()
{
  /* 枚举表的默认值就是「本核心编译进去的安全类型」，
     正好给界面用来把不支持的勾选项置灰。 */
  return rfb::SecurityClient::secTypes.getValueStr();
}

void VncSession::setX509CA(const char* path)
{
#ifdef HAVE_GNUTLS
  if (path != nullptr)
    rfb::CSecurityTLS::X509CA.setParam(path);
#else
  (void)path;
#endif
}

void VncSession::setX509CRL(const char* path)
{
#ifdef HAVE_GNUTLS
  if (path != nullptr)
    rfb::CSecurityTLS::X509CRL.setParam(path);
#else
  (void)path;
#endif
}

void VncSession::requestScreenLayout(int width, int height,
                                     const int* screens, int count)
{
  /* count = **屏幕数**（不是 int 个数）；screens 数组每屏 4 个 int
     (x, y, w, h)，所以实际读取 count*4 个 int。C ABI 拿不到真实长度，
     count 传错或被恶意值撑大就是越界读，直接读进别人的内存。
     现实里屏幕数不可能超过 64 个，超过的一律拒绝。
     （vnc_request_remote_size 内部传 count=1，即单屏 4 个 int，与语义一致。） */
  constexpr int kMaxScreens = 64;

  std::vector<int> copy;
  if (screens != nullptr && count > 0 && count <= kMaxScreens)
    copy.assign(screens, screens + static_cast<size_t>(count) * 4);

  enqueue([this, width, height, copy]() {
    rfb::ScreenSet layout;
    const int screenCount = static_cast<int>(copy.size() / 4);
    for (int i = 0; i < screenCount; i++) {
      const int* s = &copy[static_cast<size_t>(i) * 4];
      layout.add_screen(rfb::Screen(static_cast<uint32_t>(i),
                                    s[0], s[1], s[2], s[3], 0));
    }
    /* 服务器没通告 SetDesktopSize 能力时，writeSetDesktopSize 会抛
       logic_error。协议允许服务器忽略这个请求，这不是致命错误。
       不 catch 的话事件循环会把它当成协议损坏、关连接——用户看到的
       就是「一拉窗口就重连、窗口弹回拉伸前的尺寸」。
       注意：这里必须照常发请求、只吞异常。不能像之前那样提前 return
       ——那会把「服务器支持」的情况也一起禁掉，变成「拖窗口不重连
       但也永远不自适应」。 */
    try {
      rfb::CConnection::requestScreenLayout(width, height, layout);
    } catch (const std::logic_error&) {
      vlog.debug("Server does not support SetDesktopSize, "
                 "ignoring resize request to %dx%d", width, height);
    }
  });
}

//////////////////////////// CConnection 回调 ////////////////////////////

void VncSession::getUserPasswd(std::string* user, std::string* password)
{
  if (cb_.on_credentials == nullptr) {
    vlog.error("Server requires credentials but no callback is registered");
    throw rfb::auth_cancelled();
  }

  std::vector<char> userBuf(credentialBufSize, '\0');
  std::vector<char> passBuf(credentialBufSize, '\0');

  int ok = 0;
  /* 凭据回调嵌在认证协议栈最深处，异常穿透的破坏最大。 */
  if (!safeCallback("on_credentials", [&]() {
        ok = cb_.on_credentials(cb_.ud, host_.c_str(), isSecure() ? 1 : 0,
                                user ? userBuf.data() : nullptr, user ? userBuf.size() : 0,
                                password ? passBuf.data() : nullptr,
                                password ? passBuf.size() : 0);
      })) {
    throw rfb::auth_cancelled();
  }
  userBuf.back() = '\0';
  passBuf.back() = '\0';

  if (ok == 0)
    throw rfb::auth_cancelled();

  if (password != nullptr)
    *password = std::string(passBuf.data());
  if (user != nullptr)
    *user = std::string(userBuf.data());
}

bool VncSession::verifyCertificate(unsigned int status,
                                   const uint8_t* certificate,
                                   size_t length)
{
  if (cb_.on_verify_cert == nullptr) {
    vlog.error("Certificate verification requested but no callback registered");
    return false;
  }

  /* 验证失败（含回调抛异常）一律按「拒绝」处理，绝不放行。 */
  bool accepted = false;
  if (!safeCallback("on_verify_cert", [&]() {
        accepted = cb_.on_verify_cert(cb_.ud, status, certificate, length) != 0;
      }))
    return false;
  return accepted;
}

bool VncSession::verifyHostKey(const uint8_t* key, size_t length,
                               const char* fingerprint)
{
  if (cb_.on_verify_hostkey == nullptr) {
    vlog.error("Host key verification requested but no callback registered");
    return false;
  }

  bool accepted = false;
  if (!safeCallback("on_verify_hostkey", [&]() {
        accepted = cb_.on_verify_hostkey(cb_.ud, key, length, fingerprint) != 0;
      }))
    return false;
  return accepted;
}

void VncSession::initDone()
{
  const int width = server.width();
  const int height = server.height();

  vlog.info("Connection established, remote desktop %dx%d", width, height);

  auto* fb = new rfb::ManagedPixelBuffer(fixedPF, width, height);
  rfb::CConnection::setFramebuffer(fb);
  internalFb_ = fb;

  /* 强制服务器切换到我们固定的 32bpp BGRX 格式。 */
  setPF(fixedPF);

  if (cb_.on_server_init != nullptr) {
    safeCallback("on_server_init", [&]() {
      cb_.on_server_init(cb_.ud, width, height, server.name(),
                         32, 24, 16, 8, 0);
    });
  }
}

void VncSession::resizeFramebuffer()
{
  const int width = server.width();
  const int height = server.height();

  if (width <= 0 || height <= 0)
    return;

  /* 尺寸超出 ManagedPixelBuffer 上限时，基类 setExtendedDesktopSize 已经
     把 server 尺寸改成新值，这里 new 会抛 out_of_range。若直接让异常
     冒出去，server 和 framebuffer 尺寸不一致，基类末尾的 assert 会失败
     （release 下被跳过 → 后续解码按错误尺寸越界）。回滚 server 到旧
     framebuffer 尺寸，保持画面可用，并记录错误。 */
  constexpr int kMaxSide = 16384;
  if (width > kMaxSide || height > kMaxSide) {
    if (internalFb_ != nullptr) {
      server.setDimensions(internalFb_->width(), internalFb_->height());
      vlog.error("Requested framebuffer size %dx%d exceeds %d, ignored",
                 width, height, kMaxSide);
    }
    return;
  }

  auto* fb = new rfb::ManagedPixelBuffer(fixedPF, width, height);
  rfb::CConnection::setFramebuffer(fb);
  internalFb_ = fb;

  if (cb_.on_resize != nullptr)
    safeCallback("on_resize", [&]() { cb_.on_resize(cb_.ud, width, height); });
}

void VncSession::setExtendedDesktopSize(unsigned reason, unsigned result,
                                        int w, int h,
                                        const rfb::ScreenSet& layout)
{
  /* 基类会在需要时调用 resizeFramebuffer()，由它触发 on_resize。 */
  rfb::CConnection::setExtendedDesktopSize(reason, result, w, h, layout);
}

void VncSession::setCursor(int width, int height,
                           const core::Point& hotspot,
                           const uint8_t* data)
{
  rfb::CConnection::setCursor(width, height, hotspot, data);

  if (cb_.on_cursor != nullptr) {
    safeCallback("on_cursor", [&]() {
      cb_.on_cursor(cb_.ud, width, height, hotspot.x, hotspot.y, data);
    });
  }
}

void VncSession::setCursorPos(const core::Point& pos)
{
  if (cb_.on_cursor_pos != nullptr)
    safeCallback("on_cursor_pos", [&]() { cb_.on_cursor_pos(cb_.ud, pos.x, pos.y); });
}

void VncSession::setName(const char* name)
{
  rfb::CConnection::setName(name);

  if (cb_.on_name != nullptr)
    safeCallback("on_name", [&]() { cb_.on_name(cb_.ud, name); });
}

void VncSession::bell()
{
  if (cb_.on_bell != nullptr)
    safeCallback("on_bell", [&]() { cb_.on_bell(cb_.ud); });
}

void VncSession::fence(uint32_t flags, unsigned len, const uint8_t data[])
{
  /* 收到服务器的 fence：如果手里有一条测量在路上，算 RTT。
     fenceFlagRequest = 1<<31（0x80000000）表示这是「请求」。
     我们要的是服务器的**回应**——回应不带 Request 位（服务器
     SConnection::fence 回写时把 flags 清成 0），所以判断
     (flags & fenceFlagRequest) == 0。曾经写成 (flags & 0x1u)，
     0x1u 是 BlockBefore 位，不是 request 位——服务器主动发的
     supportsFence 请求（带 request 位）会被误当成回应，算出
     一条假 RTT。 */
  if (rttPending_.load(std::memory_order_relaxed) &&
      (flags & rfb::fenceFlagRequest) == 0) {
    const long long sentMs = rttSentMs_.load(std::memory_order_relaxed);
    const long long nowMs = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
    const long long elapsedMs = nowMs - sentMs;
    /* 超过 60 秒的算无效（时钟跳变或连接卡死），丢弃。 */
    if (elapsedMs >= 0 && elapsedMs < 60000) {
      rttMs_.store(static_cast<unsigned>(elapsedMs), std::memory_order_relaxed);
      /* 0ms 也是有效测量（本地/局域网），单独记标志，
         UI 不能靠 rttMs_ > 0 判断「测到没」。 */
      rttMeasured_.store(true, std::memory_order_relaxed);
    }
    /* 服务器回了 fence，说明支持，清掉「不支持」标记。 */
    rttUnsupported_.store(false, std::memory_order_relaxed);
    rttPending_.store(false, std::memory_order_relaxed);
  }

  rfb::CConnection::fence(flags, len, data);
}

void VncSession::endOfContinuousUpdates()
{
  rfb::CConnection::endOfContinuousUpdates();
}

void VncSession::serverInit(int width, int height,
                            const rfb::PixelFormat& pf, const char* name)
{
  rfb::CConnection::serverInit(width, height, pf, name);
}

bool VncSession::readAndDecodeRect(const core::Rect& r, int encoding,
                                    const rfb::PixelFormat& pf,
                                    rfb::ModifiablePixelBuffer* pb)
{
  return rfb::CConnection::readAndDecodeRect(r, encoding, pf, pb);
}

namespace {
int64_t frameSampleNowMs() {
  return std::chrono::duration_cast<std::chrono::milliseconds>(
      std::chrono::steady_clock::now().time_since_epoch()).count();
}
}

void VncSession::resetFrameSamples()
{
  std::lock_guard<std::mutex> lock(frameSamplesMutex_);
  frameSamples_.reset();
  frameSamplesContinuous_ = false;
}

void VncSession::onFrameRequestSent()
{
  const auto now = frameSampleNowMs();
  std::lock_guard<std::mutex> lock(frameSamplesMutex_);
  if (!frameSamplesContinuous_) frameSamples_.request(now);
}

void VncSession::onContinuousUpdatesEnabled()
{
  std::lock_guard<std::mutex> lock(frameSamplesMutex_);
  frameSamples_.reset();
  frameSamplesContinuous_ = true;
}

void VncSession::framebufferUpdateStart()
{
  // 先消费上一请求，再让基类发下一请求；时间差不保证帧属于该请求。
  const auto now = frameSampleNowMs();
  {
    std::lock_guard<std::mutex> lock(frameSamplesMutex_);
    if (!frameSamplesContinuous_) frameSamples_.frame(now);
  }
  /* 记下这一帧开始时的字节位置和时间，用来算吞吐。 */
  if (sock_ != nullptr) {
    try { updateStartPos_ = sock_->inStream().pos(); } catch (...) { }
  }
  updateStartTime_ = std::chrono::steady_clock::now();
  /* 活 12：本帧增量在**帧开始时清零**，而不是只靠帧末清。
     为什么必须在这里清：如果上一帧被中断（断线、协议错误、异常路径），
     帧末的 RAII 就不会执行，残留的增量会算进下一帧，污染数据。
     这里清零保证每次统计都从干净的起点开始。 */
  frameDecodeUs_ = 0;
  frameCopyUs_ = 0;
  dirtyRects_.clear();

  rfb::CConnection::framebufferUpdateStart();
}

void VncSession::framebufferUpdateEnd()
{
  /* 活 12 打点：**整帧墙钟耗时**（区间 A）。
     起点是 framebufferUpdateStart 里记的 updateStartTime_——**不是本函数入口**。
     为什么必须从那里算：解码发生在 dataRect/readAndDecodeRect（基类），
     早在本函数之前就完成了。从本函数入口计时会**漏掉整段解码**（审查发现）。

     ⚠️ **口径限制（重要，别当互斥分段用）**：
     这是**墙钟时间**，包含「读网络 + 等待 + 解码 + 拷贝」的总和。这些组成部分
     在时间上**可以重叠**（例如服务端正在发下一段数据时客户端在解码上一段），
     所以 **diagFrameUs ≠ diagDecodeUs + diagCopyUs + 其它**——
     不能用减法拆出「其它」，那样算出的百分比没有物理意义（协作方审查指出）。
     正确用法：把三者当**独立的观测值**分别报告（每帧平均解码耗时、
     每帧平均拷贝耗时、每帧墙钟总耗时），不强行凑成 100%。
     服务端生成与网络传输更是不同进程/不同机器上的事，与 A 无可比性。 */
  struct FrameTimer {
    VncSession* self;
    std::chrono::steady_clock::time_point start;
    ~FrameTimer() {
      const auto frameUs = static_cast<unsigned long long>(
          std::chrono::duration_cast<std::chrono::microseconds>(
              std::chrono::steady_clock::now() - start).count());
      /* 活 12：**帧末一次性发布** A/B/C + 已完成帧数。
         三个值必须在同一把锁里一起写，否则读侧会拿到「A 已加 B 未加」的
         半帧状态（审查指出，单变量 atomic 保证不了同帧性）。
         这里的 B/C 是**本帧增量**（在本帧开始时清零的成员），
         发布时累加进快照。 */
      std::lock_guard<std::mutex> lock(self->frameTimingMutex_);
      self->frameTimingSnapshot_.frameUs += frameUs;
      self->frameTimingSnapshot_.decodeUs += self->frameDecodeUs_;
      self->frameTimingSnapshot_.copyUs += self->frameCopyUs_;
      self->frameTimingSnapshot_.completedFrames += 1;
      self->frameDecodeUs_ = 0;
      self->frameCopyUs_ = 0;
    }
  } frameTimer{this, updateStartTime_};

  rfb::CConnection::framebufferUpdateEnd();

  copyToExternal();

  statUpdates_.fetch_add(1, std::memory_order_relaxed);

  /* 帧间隔：这一帧和上一帧的时间差。第一帧没有上一帧，
     保持 0（界面显示成「—」）。 */
  {
    const auto now = std::chrono::steady_clock::now();
    if (lastFrameTime_.time_since_epoch().count() != 0) {
      const auto gapMs = std::chrono::duration_cast<std::chrono::milliseconds>(
          now - lastFrameTime_).count();
      /* 超过 10 秒的间隔不合理（更可能是空闲后恢复），钳到上限。 */
      if (gapMs >= 0 && gapMs < 10000)
        frameGapMs_.store(static_cast<unsigned>(gapMs), std::memory_order_relaxed);
    }
    lastFrameTime_ = now;
  }

  /* 在事件循环线程里累加字节数：跨线程读 inStream().pos() 是竞态。 */
  if (sock_ != nullptr) {
    try {
      const unsigned long long pos = sock_->inStream().pos();
      const unsigned long long previous = updateStartPos_;
      if (pos >= previous)
        statBytes_.fetch_add(pos - previous, std::memory_order_relaxed);
    } catch (...) {
    }
  }

  updateBandwidthEstimate();

  if (cb_.on_frame_update != nullptr) {
    /* 把本帧每个脏矩形单独通知 UI，UI 只重绘变化区域。
       没有脏矩形（异常路径）时退回整帧，保证画面不会漏更新。
       注意：dirtyRects_ 在 copyToExternal() 里被消费——这里必须在
       调用之后、且 copyToExternal 不 clear（它只读），顺序才安全。 */
    safeCallback("on_frame_update", [&]() {
      if (dirtyRects_.empty()) {
        cb_.on_frame_update(cb_.ud, 0, 0, server.width(), server.height());
      } else {
        for (const core::Rect& r : dirtyRects_)
          cb_.on_frame_update(cb_.ud, r.tl.x, r.tl.y,
                              r.width(), r.height());
      }
    });
  }
}

void VncSession::updateBandwidthEstimate()
{
  /* 逐条对照原版 CConn::framebufferUpdateEnd：用本次更新期间收到的
     字节数除以耗时得到瞬时带宽，再用带权重的指数滑动平均平滑。
     耗时越长权重越大（最多 20%），避免单帧抖动把估算带偏。 */
  if (sock_ == nullptr)
    return;

  unsigned long long nowPos = 0;
  try { nowPos = sock_->inStream().pos(); } catch (...) { return; }

  const auto now = std::chrono::steady_clock::now();
  const auto elapsedUs = std::chrono::duration_cast<std::chrono::microseconds>(
      now - updateStartTime_).count();
  const unsigned long long elapsed = elapsedUs > 0
      ? static_cast<unsigned long long>(elapsedUs) : 1ULL;

  /* 计数器可能回退（重连后归零），先判大小再相减，别绕回天文数字。 */
  const unsigned long long delta = nowPos >= updateStartPos_
      ? nowPos - updateStartPos_ : 0ULL;
  const unsigned long long bps = delta * 8ULL * 1000000ULL / elapsed;

  /* 权重 = 耗时 / 窗口，单位换算成百万分之一，上限 20%。
     对应原版 weight = elapsed * 1000 / bpsEstimateWindow，clamp 到 200000。 */
  constexpr unsigned long long kWindowUs = 1000000ULL;   /* 1 秒 */
  unsigned long long weight = elapsed * 1000000ULL / kWindowUs;
  if (weight > 200000ULL)
    weight = 200000ULL;

  const unsigned long long previous = bpsEstimate_.load(std::memory_order_relaxed);
  const unsigned long long smoothed =
      (previous * (1000000ULL - weight) + bps * weight) / 1000000ULL;
  bpsEstimate_.store(smoothed, std::memory_order_relaxed);

  /* 自动选择质量：12~16 Mbps 是滞回带，带宽在阈值附近抖动时
     不会每帧反复切换。对照原版 CConn::updateQualityLevel。 */
  if (autoSelectQuality_.load()) {
    const int current = getQualityLevel();
    int next;
    if (current == 8)
      next = (smoothed < 12000000ULL) ? 6 : 8;
    else
      next = (smoothed > 16000000ULL) ? 8 : 6;
    if (next != current) {
      try { setQualityLevel(next); } catch (...) { }
    }
  }
}

void VncSession::setAutoSelectQuality(bool enabled)
{
  autoSelectQuality_.store(enabled);
}

bool VncSession::dataRect(const core::Rect& r, int encoding)
{
  bool ret = rfb::CConnection::dataRect(r, encoding);
  /* 只有真正解码成功的矩形才计入像素数，和原版 CConn::dataRect 一致。 */
  if (ret) {
    statPixels_.fetch_add(static_cast<unsigned>(r.area()),
                          std::memory_order_relaxed);
    /* 记下这块脏矩形：copyToExternal 只把变化区域从内部帧缓冲
       搬到 UI 快照，静止桌面不再每帧全量 memcpy 44MB。
       dataRect 是每个矩形解码的唯一入口，放这里最可靠。 */
    if (!r.is_empty())
      dirtyRects_.push_back(r);
  }
  return ret;
}

VncSession::Stats VncSession::copyStats() const
{
  Stats stats{};
  stats.updates = statUpdates_.load(std::memory_order_relaxed);
  stats.pixels = statPixels_.load(std::memory_order_relaxed);
  stats.bitsPerSecond = bpsEstimate_.load(std::memory_order_relaxed);
  /* 累计字节数用 64 位，避免大流量（>4GB）后回绕清零。 */
  const unsigned long long total = statBytes_.load(std::memory_order_relaxed);
  stats.bytes = total > 0xFFFFFFFFULL ? 0xFFFFFFFFu : static_cast<unsigned>(total);
  /* 扩展统计：延迟、帧间隔、丢帧。 */
  stats.rttMs = rttMs_.load(std::memory_order_relaxed);
  stats.lastFrameGapMs = frameGapMs_.load(std::memory_order_relaxed);
  stats.droppedFrames = droppedFrames_.load(std::memory_order_relaxed);
  stats.rttUnsupported = rttUnsupported_.load(std::memory_order_relaxed) ? 1u : 0u;
  stats.rttMeasured = rttMeasured_.load(std::memory_order_relaxed) ? 1u : 0u;
  /* 剪贴板接收诊断计数（活 2）：诊断计数器在基类 CConnection（本类即其
     子类）里，protected，事件循环线程写、此处读——atomic relaxed 快照。 */
  stats.clipServerCutText = diagServerCutTextCount.load(std::memory_order_relaxed);
  stats.clipNotify = diagClipboardNotifyCount.load(std::memory_order_relaxed);
  stats.clipProvide = diagClipboardProvideCount.load(std::memory_order_relaxed);
  stats.clipCaps = diagClipboardCapsReceived.load(std::memory_order_relaxed) ? 1u : 0u;
  /* 活 6：Apple 通道状态（供托管层区分通道类型与可观测降级）。 */
  stats.appleChannelState =
      diagAppleChannelState.load(std::memory_order_relaxed);
  stats.appleGuardBlocked =
      diagAppleGuardBlockedCount.load(std::memory_order_relaxed);
  /* #47：文件粘贴能力（只读探测结论）。基类的成员是普通 int，
     事件循环线程写、这里读——用 relaxed 快照足够（不需要与其它字段
     保持同一时刻的原子一致）。 */
  stats.filePasteCapability = static_cast<unsigned>(getFilePasteCapability());
  /* #79：因队列满被丢弃的操作数。发版前的「滚轮滚两圈只动一点」查不出
     原因，就是因为这里原来**静默丢弃**——发送方以为发出去了。 */
  stats.droppedQueuedEvents = droppedQueuedEvents_.load(std::memory_order_relaxed);
  FrameRequestSamples frameSnapshot;
  {
    std::lock_guard<std::mutex> lock(frameSamplesMutex_);
    frameSnapshot = frameSamples_;
    stats.frameRequestUnavailableContinuous = frameSamplesContinuous_ ? 1u : 0u;
  }
  const auto sampleResult = frameSnapshot.snapshot(frameSampleNowMs());
  stats.frameRequestMedianMs = sampleResult.medianMs;
  stats.frameRequestSampleCount = sampleResult.count;
  // 活 12 计时快照：锁内一次性复制，保证 A/B/C 与 completedFrames
  // 属于同一批已完成帧（分别读三个 atomic 会读到半帧状态）。
  FrameTimingSnapshot timing;
  {
    std::lock_guard<std::mutex> lock(frameTimingMutex_);
    timing = frameTimingSnapshot_;
  }
  stats.diagDecodeUs = timing.decodeUs;
  stats.diagCopyUs = timing.copyUs;
  stats.diagFrameUs = timing.frameUs;
  stats.diagCompletedFrames = timing.completedFrames;
  return stats;
}

void VncSession::measureRtt()
{
  /* Fence 是 RFB 的「同步点」：发一条带请求标志的 fence，
     服务器原样回来，收到时算时间差就是 RTT。
     这是 TigerVNC 标准的测延迟方式，不需要额外协议。

     ⚠ 关键前提：服务器必须**先通告支持 fence**（`server.supportsFence`
     为 true，由 CConnection::fence 收到服务器主动发的 fenceFlagRequest
     时置位，见 VNCSConnectionST::supportsFence()）。TigerVNC 服务端在
     握手后就会发这条通告。

     有些服务器（Apple Remote Desktop / macOS 屏幕共享、部分 RealVNC/
     UltraVNC 老版本）压根不支持 fence 扩展。对它们主动发 fence 是
     **致命错误**：服务器收到不认识的私有消息类型，直接断开 TCP 连接。
     因为出画后（_receivedFrame=true）断线被判定为「可重连」，于是
     「连上 → 3 秒后发 fence → 服务器踢 → 重连 → 再被踢」死循环。

     所以：服务器没通告支持，就绝不发，直接标记「不支持」，UI 显示
     「不支持」。不能反过来强行置 server.supportsFence=true 再发。 */

  /* 未连接（事件循环没起来）时直接返回，不往队列里塞操作。
     判空用原子的 loopStarted_，**不能**读裸指针 sock_：measureRtt
     由 UI 线程的统计定时器调用，而 sock_ 是普通指针、由事件循环
     线程写，跨线程读是数据竞争（x64 上不撕裂，但标准意义是 UB）。
     loopStarted_ 是 atomic，UI 线程读安全。 */
  if (!loopStarted_.load(std::memory_order_relaxed))
    return;

  /* 同一时间只允许一条测量在路上：fence 是异步的，
     如果每次都发，服务器没回时又发新的，时间戳就乱了。 */
  bool expected = false;
  if (!rttPending_.compare_exchange_strong(expected, true)) {
    /* 已有一条在飞：超过 2 秒还没回应，判定服务器不支持 fence。 */
    const long long sentMs = rttSentMs_.load(std::memory_order_relaxed);
    const long long nowMs = std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
    if (nowMs - sentMs > 2000) {
      rttUnsupported_.store(true, std::memory_order_relaxed);
      rttPending_.store(false, std::memory_order_relaxed);
    }
    return;
  }

  rttSentMs_.store(std::chrono::duration_cast<std::chrono::milliseconds>(
      std::chrono::steady_clock::now().time_since_epoch()).count(),
      std::memory_order_relaxed);
  /* 必须把 fence 排进事件循环队列再发，不能在这里直接写网络流。
     原因：measureRtt() 由 UI 线程的统计定时器每秒调用，而 writer()/
     outStream() 是事件循环线程专用的——两个线程同时写同一个输出流，
     协议字节会交错成垃圾，服务器收到后直接断开，表现为
     「连上 → 立刻断 → 自动重连 → 再断」的死循环。
     所有其他发送操作（sendKey/sendPointer/...）都走 enqueue，
     这里之前漏了，是 RTT 从「永不发」改成「真发」后才暴露出来的。 */
  if (!enqueue([this]() {
    try {
      /* 连接已关闭（sock_ 为空）：回滚 pending，否则它会一直悬着
         到 2 秒超时，期间真实的 fence 回应都被误判成「还在飞那条」。 */
      if (sock_ == nullptr) {
        rttPending_.store(false, std::memory_order_relaxed);
        return;
      }
      /* 服务器没通告支持 fence（Apple Remote Desktop 等）：主动发会被
         当成未知消息直接踢掉连接。标记「不支持」后不再尝试。
         不变量（可判定）：server.supportsFence == false 时，无论
         measureRtt() 被触发多少次，客户端主动发起（flags 带 request 位
         0x80000000）的 fence 请求恒为 0 条，且 rttUnsupported_ 必须置位
         （UI 可见「不支持」而非永远「测量中」）；== true 时在飞 fence ≤1
         （rttPending_ 单飞 CAS），n 次触发至多引发 n 次请求。
         属性测试穷举 触发次数{1,2,3,5,8}×通告态{false,true} 验证此约束。

         变异验证结果（MUTANT-F1/F3，摘本层守卫）：发送行为等价但
         **用户可见行为不等价**——CMsgWriter::writeFence（CMsgWriter.cxx:138）
         第二层守卫抛 std::logic_error 被闭包 catch(...) 静默吞掉，
         服务器仍收到 0 条 fence，但 rttUnsupported_ 不置位，UI 永远
         显示「测量中…」，用户看不出支不支持 RTT（且每 2 秒超时判定
         路径反复触发）。所以本层守卫不是冗余防御，删不得。
         属性测试两条判据分别锁两个面：发送数判据锁网络行为，
         RttUnsupported 置位判据锁用户可见行为（后者能抓住摘守卫退化）。
         MUTANT-F2（守卫条件改永假）红 11 条，锁通告态可达性。
         MUTANT-F1R（落盘轮重打）：守卫短路（if (false && ...)），
         守卫体进死分支。注意：死分支里的 vlog 字串会被 MSVC 整体剔除，
         (void) 引用的静态数组也会被链接器剔除——二进制核对改用
         obj 文件字串（obj 含标记 + 红况生效，双重锁定）。 */
      if (!server.supportsFence) {
        vlog.info("RTT: 服务器未通告 fence 支持，跳过测量（避免被断开）");
        rttUnsupported_.store(true, std::memory_order_relaxed);
        rttPending_.store(false, std::memory_order_relaxed);
        return;
      }
      vlog.debug("RTT: 发送 fence 请求测延迟");

      /* 直接 writer()->writeFence，**不能**调 CConnection::fence()。
         CConnection::fence 拿到 fenceFlagRequest 后会把 request 位剥掉
         （flags & (BlockBefore|BlockAfter) = 0）再发，而服务器
         SConnection::fence 只回应带 request 位的 fence——收到 flags=0
         直接 return，永远不回应。结果就是我们发出去的请求石沉大海，
         2 秒后误判「服务器不支持 fence」，UI 一直显示「不支持」。
         服务器自己发 supportsFence 请求（VNCSConnectionST.cxx:807）
         也是直接 writeFence(fenceFlagRequest, ...)，绕开剥离逻辑。 */
      writer()->writeFence(rfb::fenceFlagRequest, 0, nullptr);
    } catch (...) {
      rttPending_.store(false, std::memory_order_relaxed);
    }
  })) {
    /* 入队失败（事件队列已满）：fence 根本没发出去，立刻回滚
       pending 标志。否则它会一直悬着到 2 秒超时，期间真实的 fence
       回应都被误判成「还在飞那条」，RTT 统计卡住不动。 */
    rttPending_.store(false, std::memory_order_relaxed);
  }
}

void VncSession::setColourMapEntries(int firstColour, int nColours,
                                     uint16_t* rgbs)
{
  rfb::CConnection::setColourMapEntries(firstColour, nColours, rgbs);
}

void VncSession::serverCutText(const char* str)
{
  // 不变量：已有正文时只交付一次，不能再通过通告触发同一正文的缓存回读。
  // 只有通告回调的调用方仍可按原流程自行请求正文。
  if (cb_.on_clipboard == nullptr) {
    rfb::CConnection::serverCutText(str);
    return;
  }
  cacheServerCutText(str);

  safeCallback("on_clipboard", [&]() { cb_.on_clipboard(cb_.ud, str); });
}

void VncSession::setLEDState(unsigned int state)
{
  rfb::CConnection::setLEDState(state);

  if (cb_.on_led != nullptr)
    safeCallback("on_led", [&]() { cb_.on_led(cb_.ud, state); });
}

void VncSession::clipboardCaps(uint32_t flags, const uint32_t* lengths)
{
  /* 先存原子快照再转给基类：sendExtendedClipboard 在 UI 线程上
     要用它做「服务器支不支持 provide」的预检，直接读 server 的
     普通字段是跨线程数据竞争。 */
  serverClipboardFlags_.store(flags, std::memory_order_relaxed);
  rfb::CConnection::clipboardCaps(flags, lengths);
}

void VncSession::clipboardRequest(uint32_t flags)
{
  rfb::CConnection::clipboardRequest(flags);
}

void VncSession::clipboardPeek()
{
  rfb::CConnection::clipboardPeek();
}

void VncSession::clipboardNotify(uint32_t flags)
{
  rfb::CConnection::clipboardNotify(flags);
}

void VncSession::clipboardProvide(uint32_t flags, const size_t* lengths,
                                  const uint8_t* const* data)
{
  /* 保存远端提供的各格式数据。flags 的 bit i 对应第 i 种格式，
     lengths/data 按「有数据的格式」紧凑排列，所以要自己走一遍。

     先清掉 action 位（clipboardProvide=1<<28 等）：CMsgReader 只处理
     低 16 位、用大小 16 的 lengths/buffers 紧凑填充，但传进来的 flags
     是带 action 位的原始值。若不清掉，i 会走到 16..28，index 被推高，
     全靠 `i < 5` 的短路才没越界——一旦有人把边界改成 `i < 32` 就是
     栈越界。mask 掉之后 index 恒在 [0,16)，从源头消除隐患。 */
  flags &= rfb::clipboardFormatMask;
  {
    std::lock_guard<std::mutex> guard(remoteClipboard_.lock);

    remoteClipboard_.mask = 0;
    for (int i = 0; i < 5; i++)
      remoteClipboard_.data[i].clear();

    size_t index = 0;
    for (int i = 0; i < 32; i++) {
      if (!(flags & (1u << i)))
        continue;
      /* 只认前 5 种（UTF8/RTF/HTML/DIB/Files），其余格式跳过，
         但仍要消耗 index 保持对齐。 */
      if (i < 5 && index < 16 && data[index] != nullptr && lengths[index] > 0) {
        remoteClipboard_.data[i].assign(data[index], data[index] + lengths[index]);
        remoteClipboard_.mask |= (1u << i);
      }
      index++;
    }
  }

  rfb::CConnection::clipboardProvide(flags, lengths, data);
}

namespace {
/* 把 0..4 的格式下标换算成位标志（1<<index）。ABI 对外统一用位标志，
   和 rfb 协议、C# 常量保持一致；内部数组按下标存，需要时再换算。 */
constexpr uint32_t clipboardFlagOf(int index) { return 1u << index; }

/* 位标志换算回下标：只接受单个 2 的幂（<= 1<<4），否则返回 -1。
   为什么要校验：外部的 format 是位标志，传进来可能带多个位或越界，
   直接 ctz 会把「HTML|RTF」这种当 HTML 处理，语义就错了。 */
int clipboardIndexFromFlag(int flag)
{
  if (flag <= 0 || flag > (1 << 4))
    return -1;
  if ((flag & (flag - 1)) != 0)   // 不是单个 2 的幂
    return -1;
  int index = 0;
  while (!(flag & 1)) {
    flag >>= 1;
    ++index;
  }
  return index;
}
}  // namespace

std::vector<uint8_t> VncSession::getRemoteClipboard(int formatFlag) const
{
  const int index = clipboardIndexFromFlag(formatFlag);
  if (index < 0)
    return {};
  std::lock_guard<std::mutex> guard(remoteClipboard_.lock);
  return remoteClipboard_.data[index];
}

uint32_t VncSession::getRemoteClipboardMask() const
{
  std::lock_guard<std::mutex> guard(remoteClipboard_.lock);
  return remoteClipboard_.mask;
}

bool VncSession::sendExtendedClipboard(int formatFlag, const uint8_t* data,
                                        size_t len)
{
  const int index = clipboardIndexFromFlag(formatFlag);
  if (index < 0 || data == nullptr || len == 0)
    return false;

  /* 服务器没协商「提供」动作时不能发 Provide——协议上对方不认这个
     消息类型，会把连接搞乱。clipboardProvide 是能力位（1<<28），
     和格式位（1<<0..4）不是一回事，必须查它。调用方应回退到纯文本。
     读原子快照（由事件循环线程在处理 ClipboardCaps 时写入），
     不能直接读 server.clipboardFlags()——那是跨线程数据竞争。 */
  if (!(serverClipboardFlags_.load(std::memory_order_relaxed)
        & rfb::clipboardProvide))
    return false;

  /* 真正写 socket 必须投到事件循环线程：CMsgWriter 是单线程设计、
     无锁。UI 线程（本地剪贴板变化走 WndProc）直接写会和事件循环线程
     正在发的键鼠/帧请求交错，损坏协议流。和其它出站操作一样走
     enqueue，并在循环内复查连接状态。
     队列满时必须如实返回 false——否则调用方以为发出去了，实际被丢，
     剪贴板静默不同步。 */
  const uint32_t flag = clipboardFlagOf(index);
  std::vector<uint8_t> payload(data, data + len);
  return enqueue([this, flag, payload = std::move(payload)]() {
    if (state() != RFBSTATE_NORMAL)
      return;
    const size_t n = payload.size();
    const uint8_t* p = payload.data();
    try {
      writer()->writeClipboardProvide(flag, &n, &p);
    } catch (...) {
      // 写失败交给上层断线处理，这里不抛（在事件循环里）
    }
  });
}

/* 扩展剪贴板：服务器请求我们发送本地剪贴板。 */
void VncSession::handleClipboardRequest()
{
  if (cb_.on_clipboard_request != nullptr)
    safeCallback("on_clipboard_request", [&]() { cb_.on_clipboard_request(cb_.ud); });
}

/* 扩展剪贴板：远端剪贴板内容有变化（或已清空）。 */
void VncSession::handleClipboardAnnounce(bool available)
{
  if (cb_.on_clipboard_announce != nullptr) {
    safeCallback("on_clipboard_announce", [&]() {
      cb_.on_clipboard_announce(cb_.ud, available ? 1 : 0);
    });
  }
}

/* 扩展剪贴板：服务器把内容送过来了。和旧版 ServerCutText 走同一个出口。 */
void VncSession::handleClipboardData(const char* data)
{
  if (cb_.on_clipboard != nullptr)
    safeCallback("on_clipboard", [&]() { cb_.on_clipboard(cb_.ud, data); });
}

void VncSession::audioBegin()
{
  rfb::CConnection::audioBegin();
}

void VncSession::audioEnd()
{
  rfb::CConnection::audioEnd();
}

void VncSession::audioData(const uint8_t* data, size_t length)
{
  rfb::CConnection::audioData(data, length);
}

void VncSession::handleAudioBegin()
{
  /* CConnection 在真正收到 QEMU 音频伪编码后才调这里。
     没有后端（没开音频 / 没声卡）就安静忽略，不让协议层报错。 */
  if (audio_ == nullptr)
    return;
  audio_->start();
}

void VncSession::handleAudioEnd()
{
  if (audio_ == nullptr)
    return;
  audio_->stop();
}

void VncSession::handleAudioData(const uint8_t* data, size_t length)
{
  if (audio_ == nullptr || data == nullptr || length == 0)
    return;
  audio_->play(data, length);
}

void VncSession::setAudioEnabled(bool enabled)
{
  /* 必须在 connect 之前调用：supportsAudio 决定 SetEncodings 里
     要不要带 QEMU 音频伪编码，晚于初始化服务器根本不会送音频。 */
  audioEnabled_.store(enabled);
  if (enabled && audio_ == nullptr) {
    audio_ = AudioOutput::create();
    if (audio_ == nullptr) {
      /* 没有可用播放设备：保持关闭，不假装支持。 */
      audioEnabled_.store(false);
      vlog.info("No audio playback device available; audio disabled");
    }
  }
  /* 能力位在这里同步设置，connect 之后才设会太晚。 */
  supportsAudio = audioEnabled_.load();
}

bool VncSession::isAudioAvailable() const
{
  return audio_ != nullptr;
}
