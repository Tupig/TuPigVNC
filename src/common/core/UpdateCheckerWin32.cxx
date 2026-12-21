/* Copyright (C) 2026 TuPigVNC Team
 *
 * This is free software; you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation; either version 2 of the License, or
 * (at your option) any later version.
 *
 * This software is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this software; if not, write to the Free Software
 * Foundation, Inc., 59 Temple Place - Suite 330, Boston, MA  02111-1307,
 * USA.
 */

#ifdef _WIN32

#include <core/UpdateChecker.h>
#include <core/Platform.h>

#include <windows.h>
#include <bcrypt.h>
#include <shellapi.h>
#include <winhttp.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

namespace core
{

/* 进程级取消标志：UI 线程置位，下载/校验循环每块检查。
   下载在独立 Task 线程上跑，用原子变量避免数据竞争。
   一次更新只对应一个下载，用进程级单例足够（同一时刻只允许一个更新流程）。 */
static std::atomic<bool> g_updateCancelled{false};

void UpdateChecker::requestCancel()
{
  g_updateCancelled.store(true, std::memory_order_release);
}

void UpdateChecker::resetCancel()
{
  g_updateCancelled.store(false, std::memory_order_release);
}

bool UpdateChecker::isCancelled()
{
  return g_updateCancelled.load(std::memory_order_acquire);
}

namespace detail
{

/* URL 分解结果 */
struct UrlParts
{
  std::wstring scheme;
  std::wstring host;
  std::wstring path;
  INTERNET_PORT port = INTERNET_DEFAULT_HTTPS_PORT;
  bool https = true;
};

bool parseUrl(const std::string& url, UrlParts* parts)
{
  std::wstring wurl = widen(url);
  URL_COMPONENTS uc;
  ZeroMemory(&uc, sizeof(uc));
  uc.dwStructSize = sizeof(uc);

  wchar_t host[256] = {};
  wchar_t path[2048] = {};
  uc.lpszHostName = host;
  uc.dwHostNameLength = 255;
  uc.lpszUrlPath = path;
  uc.dwUrlPathLength = 2047;

  if (!WinHttpCrackUrl(wurl.c_str(), 0, 0, &uc))
    return false;

  parts->host = host;
  parts->path = path;
  parts->port = uc.nPort;
  parts->https = (uc.nScheme == INTERNET_SCHEME_HTTPS);
  return true;
}

bool httpGet(const std::string& url, std::string* response, std::string* error)
{
  UrlParts parts;
  if (!parseUrl(url, &parts))
  {
    if (error)
      *error = "无效的网址";
    return false;
  }

  HINTERNET session =
      WinHttpOpen(L"TuPigVNC-Updater/0.0.1", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
                  WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
  if (!session)
  {
    if (error)
      *error = "无法初始化 WinHTTP 会话";
    return false;
  }

  // 默认超时长达 30 秒，被墙时会让调用方（尤其是关窗时的析构）卡死。
  // 连接/发送/接收各 3 秒，整体 5 秒，超时即失败。
  WinHttpSetTimeouts(session, 3000, 3000, 3000, 5000);

  HINTERNET connection =
      WinHttpConnect(session, parts.host.c_str(), parts.port, 0);
  if (!connection)
  {
    WinHttpCloseHandle(session);
    if (error)
      *error = "无法连接到服务器";
    return false;
  }

  HINTERNET request = WinHttpOpenRequest(
      connection, L"GET", parts.path.c_str(), nullptr, WINHTTP_NO_REFERER,
      WINHTTP_DEFAULT_ACCEPT_TYPES, parts.https ? WINHTTP_FLAG_SECURE : 0);
  if (!request)
  {
    WinHttpCloseHandle(connection);
    WinHttpCloseHandle(session);
    if (error)
      *error = "无法创建 HTTP 请求";
    return false;
  }

  /* GitHub API 要求提供 User-Agent */
  WinHttpAddRequestHeaders(request,
                           L"User-Agent: TuPigVNC-Updater\r\nAccept: "
                           L"application/vnd.github+json\r\n",
                           static_cast<DWORD>(-1), WINHTTP_ADDREQ_FLAG_ADD);

  /* 忽略证书错误在此处不处理，保持默认校验 */

  if (!WinHttpSendRequest(request, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                          WINHTTP_NO_REQUEST_DATA, 0, 0, 0) ||
      !WinHttpReceiveResponse(request, nullptr))
  {
    WinHttpCloseHandle(request);
    WinHttpCloseHandle(connection);
    WinHttpCloseHandle(session);
    if (error)
      *error = "HTTP 请求失败";
    return false;
  }

  DWORD status = 0;
  DWORD statusSize = sizeof(status);
  WinHttpQueryHeaders(request,
                      WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                      WINHTTP_HEADER_NAME_BY_INDEX, &status, &statusSize,
                      WINHTTP_NO_HEADER_INDEX);
  if (status < 200 || status >= 300)
  {
    WinHttpCloseHandle(request);
    WinHttpCloseHandle(connection);
    WinHttpCloseHandle(session);
    if (error)
      *error = "服务器返回状态码 " + std::to_string(status);
    return false;
  }

  response->clear();

  /*
   * 读取循环必须区分「正常结束」与「读取失败」。
   * 原实现失败时只 break，循环后无条件 return true，会把截断的
   * 响应当成完整内容写盘；若发布没有 .sha256 资产，残缺的安装包
   * 会被直接执行。
   */
  /* 响应体上限：更新检查读的是 release JSON、校验文件，正常远小于
     1MB；32MB 足够覆盖边缘情况。不设上限的话，异常/恶意服务器返回
     超大响应会把内存吃光（OOM）。用累计长度判断，兼容 chunked
     编码（此时没有 Content-Length）。 */
  constexpr size_t kMaxResponseBytes = 32u * 1024u * 1024u;

  bool failed = false;
  std::string failReason;
  for (;;)
  {
    DWORD available = 0;
    if (!WinHttpQueryDataAvailable(request, &available))
    {
      failed = true;
      failReason = "查询可用数据失败（错误码 " +
                   std::to_string(GetLastError()) + "）";
      break;
    }
    if (available == 0)
      break; /* 正常结束 */
    if (response->size() + available > kMaxResponseBytes)
    {
      failed = true;
      failReason = "响应超过 " + std::to_string(kMaxResponseBytes) + " 字节上限";
      break;
    }
    std::string buffer(available, '\0');
    DWORD read = 0;
    if (!WinHttpReadData(request, &buffer[0], available, &read))
    {
      failed = true;
      failReason = "读取响应数据失败（错误码 " +
                   std::to_string(GetLastError()) + "）";
      break;
    }
    response->append(buffer.data(), read);
  }

  WinHttpCloseHandle(request);
  WinHttpCloseHandle(connection);
  WinHttpCloseHandle(session);

  if (failed)
  {
    response->clear(); /* 丢弃残缺数据，避免被当成完整下载 */
    if (error)
      *error = "下载中断：" + failReason;
    return false;
  }
  return true;
}

/* 流式下载到文件：每读一块就写盘并回报进度，不把整个安装包读进内存。
   progress 为空时等价于纯下载。total 从 Content-Length 拿，拿不到给 0。 */
bool httpDownloadToFile(const std::string& url, const std::wstring& destPathW,
                        const UpdateChecker::ProgressFn& progress,
                        std::string* error)
{
  UrlParts parts;
  if (!parseUrl(url, &parts))
  {
    if (error)
      *error = "无效的网址";
    return false;
  }

  HINTERNET session =
      WinHttpOpen(L"TuPigVNC-Updater/0.0.1", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
                  WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
  if (!session)
  {
    if (error)
      *error = "无法初始化 WinHTTP 会话";
    return false;
  }

  /* 下载安装包可能几十 MB，超时给宽松些，但别无限等。 */
  WinHttpSetTimeouts(session, 15000, 15000, 15000, 60000);

  HINTERNET connection =
      WinHttpConnect(session, parts.host.c_str(), parts.port, 0);
  if (!connection)
  {
    WinHttpCloseHandle(session);
    if (error)
      *error = "无法连接到服务器";
    return false;
  }

  HINTERNET request = WinHttpOpenRequest(
      connection, L"GET", parts.path.c_str(), nullptr, WINHTTP_NO_REFERER,
      WINHTTP_DEFAULT_ACCEPT_TYPES, parts.https ? WINHTTP_FLAG_SECURE : 0);
  if (!request)
  {
    WinHttpCloseHandle(connection);
    WinHttpCloseHandle(session);
    if (error)
      *error = "无法创建 HTTP 请求";
    return false;
  }

  WinHttpAddRequestHeaders(request,
                           L"User-Agent: TuPigVNC-Updater\r\n",
                           static_cast<DWORD>(-1), WINHTTP_ADDREQ_FLAG_ADD);

  if (!WinHttpSendRequest(request, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                          WINHTTP_NO_REQUEST_DATA, 0, 0, 0) ||
      !WinHttpReceiveResponse(request, nullptr))
  {
    WinHttpCloseHandle(request);
    WinHttpCloseHandle(connection);
    WinHttpCloseHandle(session);
    if (error)
      *error = "HTTP 请求失败";
    return false;
  }

  DWORD status = 0;
  DWORD statusSize = sizeof(status);
  WinHttpQueryHeaders(request,
                      WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                      WINHTTP_HEADER_NAME_BY_INDEX, &status, &statusSize,
                      WINHTTP_NO_HEADER_INDEX);
  if (status < 200 || status >= 300)
  {
    WinHttpCloseHandle(request);
    WinHttpCloseHandle(connection);
    WinHttpCloseHandle(session);
    if (error)
      *error = "服务器返回状态码 " + std::to_string(status);
    return false;
  }

  /* 总大小（Content-Length），拿不到给 0（进度按未知处理）。 */
  unsigned long long total = 0;
  {
    wchar_t lenBuf[32] = {};
    DWORD lenSize = sizeof(lenBuf) - sizeof(wchar_t);
    if (WinHttpQueryHeaders(request, WINHTTP_QUERY_CONTENT_LENGTH,
                            WINHTTP_HEADER_NAME_BY_INDEX, lenBuf, &lenSize,
                            WINHTTP_NO_HEADER_INDEX))
      total = _wcstoui64(lenBuf, nullptr, 10);
  }

  FILE* file = _wfopen(destPathW.c_str(), L"wb");
  if (!file)
  {
    WinHttpCloseHandle(request);
    WinHttpCloseHandle(connection);
    WinHttpCloseHandle(session);
    if (error)
      *error = "无法写入安装包文件";
    return false;
  }

  bool failed = false;
  std::string failReason;
  unsigned long long downloaded = 0;
  /* 固定 64KB 缓冲循环读：WinHttpQueryDataAvailable 的可用字节数由
     服务器决定，直接按它分配既浪费又可能一次申请很大一块。定长缓冲
     把内存占用钉死，进度也按块回调。 */
  std::vector<char> buffer(64 * 1024);
  for (;;)
  {
    /* 用户点了取消：立刻停下，别把整个安装包下完。
       残缺文件在下面的 failed 分支统一删除。 */
    if (UpdateChecker::isCancelled())
    {
      failed = true;
      failReason = "CANCELLED";
      break;
    }

    DWORD available = 0;
    if (!WinHttpQueryDataAvailable(request, &available))
    {
      failed = true;
      failReason = "查询可用数据失败（错误码 " +
                   std::to_string(GetLastError()) + "）";
      break;
    }
    if (available == 0)
      break; /* 正常结束 */

    DWORD want = available < buffer.size()
                     ? available
                     : static_cast<DWORD>(buffer.size());
    DWORD read = 0;
    if (!WinHttpReadData(request, buffer.data(), want, &read))
    {
      failed = true;
      failReason = "读取响应数据失败（错误码 " +
                   std::to_string(GetLastError()) + "）";
      break;
    }
    if (read > 0)
    {
      if (fwrite(buffer.data(), 1, read, file) != read)
      {
        failed = true;
        failReason = "写入磁盘失败（可能磁盘空间不足）";
        break;
      }
      downloaded += read;
      if (progress)
        progress(downloaded, total, 0);
    }
    else
    {
      /* WinHttpReadData 成功但读到 0 字节：正常数据流不会这样，
         继续转会死循环，按结束处理。 */
      break;
    }
  }

  fclose(file);
  WinHttpCloseHandle(request);
  WinHttpCloseHandle(connection);
  WinHttpCloseHandle(session);

  if (failed)
  {
    DeleteFileW(destPathW.c_str()); /* 丢弃残缺文件 */
    if (error)
      /* 取消用固定标记，调用方靠它区分「用户取消」和「下载失败」，
         不能把取消显示成错误。 */
      *error = failReason == "CANCELLED" ? "CANCELLED" : "下载中断：" + failReason;
    return false;
  }
  return true;
}

} // namespace detail

bool UpdateChecker::downloadFile(const std::string& url,
                                 const std::string& destPath,
                                 std::string* error)
{
  std::string content;
  if (!detail::httpGet(url, &content, error))
    return false;

  FILE* file = _wfopen(widen(destPath).c_str(), L"wb");
  if (!file)
  {
    if (error)
      *error = "无法写入文件：" + destPath;
    return false;
  }
  size_t written = fwrite(content.data(), 1, content.size(), file);
  fclose(file);
  if (written != content.size())
  {
    if (error)
      *error = "写入文件时发生错误";
    return false;
  }
  return true;
}

bool UpdateChecker::openInBrowser(const std::string& url)
{
  std::wstring wurl = widen(url);
  HINSTANCE result = ShellExecuteW(nullptr, L"open", wurl.c_str(), nullptr,
                                   nullptr, SW_SHOWNORMAL);
  return reinterpret_cast<INT_PTR>(result) > 32;
}

std::string UpdateChecker::tempDirectory()
{
  /* 两步调用：先用 0 长度问需要多大，再动态分配。
     固定 MAX_PATH 缓冲的话，路径超长时 GetTempPathW 返回需要的长度
     （>= MAX_PATH），旧实现直接回退 "."（当前工作目录）——安装包和
     更新脚本会写到可能不可写、还会污染程序目录的位置。 */
  DWORD len = GetTempPathW(0, nullptr);
  if (len == 0)
    return std::string();
  std::wstring path(len, L'\0');
  DWORD written = GetTempPathW(len, path.data());
  if (written == 0 || written >= len)
    return std::string();
  path.resize(written);
  while (!path.empty() && (path.back() == L'\\' || path.back() == L'/'))
    path.pop_back();
  return narrow(path);
}

std::string UpdateChecker::executablePath()
{
  /* 与 Platform 的实现保持一致，直接复用，避免两份各自维护。 */
  return getPlatform().executablePath();
}

std::string UpdateChecker::sha256OfFile(const std::string& path)
{
  std::wstring wpath = widen(path);
  FILE* file = _wfopen(wpath.c_str(), L"rb");
  if (!file)
    return std::string();

  std::string result;
  BCRYPT_ALG_HANDLE alg = nullptr;
  if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM, nullptr, 0) ==
      0)
  {
    DWORD objLen = 0;
    DWORD cbResult = 0;
    if (BCryptGetProperty(alg, BCRYPT_OBJECT_LENGTH,
                          reinterpret_cast<PUCHAR>(&objLen), sizeof(objLen),
                          &cbResult, 0) == 0)
    {
      std::vector<unsigned char> obj(objLen);
      BCRYPT_HASH_HANDLE hash = nullptr;
      if (BCryptCreateHash(alg, &hash, obj.data(), objLen, nullptr, 0, 0) == 0)
      {
        unsigned char buffer[65536];
        size_t read;
        while ((read = fread(buffer, 1, sizeof(buffer), file)) > 0)
          BCryptHashData(hash, buffer, static_cast<ULONG>(read), 0);

        unsigned char digest[32];
        if (BCryptFinishHash(hash, digest, sizeof(digest), 0) == 0)
        {
          char hex[65];
          for (int i = 0; i < 32; ++i)
            sprintf(hex + i * 2, "%02x", digest[i]);
          hex[64] = '\0';
          result = hex;
        }
        BCryptDestroyHash(hash);
      }
    }
    BCryptCloseAlgorithmProvider(alg, 0);
  }

  fclose(file);
  return result;
}

namespace
{

/* 版本号只允许字母、数字、点、下划线和短横线，防止路径穿越与命令注入 */
bool isSafeVersionString(const std::string& version)
{
  if (version.empty())
    return false;
  for (char c : version)
  {
    bool safe = (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') ||
                (c >= 'a' && c <= 'z') || c == '.' || c == '_' || c == '-';
    if (!safe)
      return false;
  }
  return true;
}

/* 下载地址只允许 GitHub 官方的 HTTPS 域名，防止被引导到恶意站点 */
bool isTrustedDownloadUrl(const std::string& url)
{
  static const wchar_t* const kTrustedHosts[] = {
      L"github.com", L"objects.githubusercontent.com", L"api.github.com",
      L"github-releases.githubusercontent.com"};
  detail::UrlParts parts;
  if (!detail::parseUrl(url, &parts) || !parts.https)
    return false;
  for (const wchar_t* host : kTrustedHosts)
  {
    if (_wcsicmp(parts.host.c_str(), host) == 0)
      return true;
  }
  return false;
}

/* 镜像前缀必须是 HTTPS。镜像不是 GitHub 域名（ghproxy 等第三方代理），
   没法套 isTrustedDownloadUrl 的白名单，但至少强制加密传输——否则
   「正在更新到某版本」这种元信息会走明文，是纵深防御缺口。内容本身
   还有官方 SHA-256 兜底，投毒装不进去。 */
bool isSecureMirror(const std::string& mirrorPrefix)
{
  detail::UrlParts parts;
  return detail::parseUrl(mirrorPrefix, &parts) && parts.https;
}

/* 给 URL 加镜像前缀：镜像做纯前缀拼接（如 https://ghproxy.com/https://github.com/...）。
   镜像只用于加速，SHA-256 校验仍用官方 checksum 文件，安全不降级。
   非 HTTPS 的镜像前缀直接忽略（退回直连），不让明文镜像悄悄生效。 */
std::string applyMirror(const std::string& url, const std::string& mirrorPrefix)
{
  if (mirrorPrefix.empty())
    return url;
  if (!isSecureMirror(mirrorPrefix))
    return url;
  std::string prefix = mirrorPrefix;
  // 前缀末尾保证有 /
  if (!prefix.empty() && prefix.back() != '/')
    prefix += '/';
  return prefix + url;
}

} // anonymous namespace

bool UpdateChecker::downloadAndInstall(const std::string& url,
                                       const std::string& checksumUrl,
                                       const std::string& version,
                                       std::string* error)
{
  return downloadAndInstall(url, checksumUrl, version, "", ProgressFn(), error);
}

bool UpdateChecker::downloadAndInstall(const std::string& url,
                                       const std::string& checksumUrl,
                                       const std::string& version,
                                       const std::string& mirrorPrefix,
                                       const ProgressFn& progress,
                                       std::string* error)
{
  /* 1. 下载与执行前先做安全校验，任何一项不通过都直接拒绝 */
  if (!isTrustedDownloadUrl(url))
  {
    if (error)
      *error = "下载地址不是可信的 GitHub 官方域名，已取消更新";
    return false;
  }
  if (!isSafeVersionString(version))
  {
    if (error)
      *error = "版本号包含非法字符，已取消更新";
    return false;
  }
  if (checksumUrl.empty())
  {
    if (error)
      *error = "该版本未提供 SHA-256 校验文件，为安全起见已取消自动安装，"
               "请前往发布页手动下载";
    return false;
  }
  if (!isTrustedDownloadUrl(checksumUrl))
  {
    if (error)
      *error = "校验文件地址不是可信的 GitHub 官方域名，已取消更新";
    return false;
  }

  /* 注意：这里不 resetCancel()。
     复位由调用方在「开始一次新的下载」之前做（见 UI 的 DownloadUpdate_Click）。
     如果放在这里，用户在安全检查通过后、下载真正开始前的几毫秒内
     点取消会被清掉，取消就丢了。 */

  std::string tempDir = tempDirectory();
  if (tempDir.empty())
  {
    /* 拿不到临时目录时绝不能退回当前工作目录——那多半不可写，还会
       把安装包撒到程序目录里。直接报错，让调用方提示用户。 */
    if (error)
      *error = "无法确定临时目录，更新下载中止。";
    return false;
  }
  std::string installer = tempDir + "\\TuPigVNC-" + version + "-setup.exe";

  /* 2. 流式下载安装包（带进度）。默认走镜像加速，镜像失败自动回退直连。
     为什么要回退：国内镜像（ghproxy 一类）经常整个挂掉、限速或返回
     5xx，只配了镜像时不回退就是「加速比直连还慢」甚至完全下不动。
     镜像只加速安装包；校验文件始终从官方地址取——镜像就算被投毒，
     SHA-256 也对不上，装不进去，安全不降级。 */
  if (progress)
    progress(0, 0, 0); /* 立刻告诉调用方「开始下载」 */

  bool downloaded = false;
  std::string mirrorError;
  if (!mirrorPrefix.empty())
  {
    std::string mirrorUrl = applyMirror(url, mirrorPrefix);
    downloaded = detail::httpDownloadToFile(mirrorUrl, widen(installer),
                                            progress, &mirrorError);
    if (!downloaded && isCancelled())
    {
      /* 用户主动取消不算镜像失败，不能偷偷转直连。 */
      DeleteFileW(widen(installer).c_str());
      if (error) *error = "CANCELLED";
      return false;
    }
  }

  if (!downloaded)
  {
    /* 镜像没配、或镜像失败：直连官方地址。
       镜像失败时把镜像的错误写进 error 更利于排查，但直连成功后要清掉。 */
    std::string directError;
    downloaded = detail::httpDownloadToFile(url, widen(installer),
                                            progress, &directError);
    if (!downloaded)
    {
      if (error)
      {
        if (!mirrorError.empty())
          *error = "镜像加速失败（" + mirrorError + "）；直连也失败（" +
                   directError + "）";
        else
          *error = directError;
      }
      return false;
    }
    if (error) error->clear(); /* 直连成功，抹掉镜像阶段的错误残留。 */
  }

  /* 取消先成功就绝不继续（尤其是绝不启动安装）。 */
  if (isCancelled())
  {
    DeleteFileW(widen(installer).c_str());
    if (error) *error = "CANCELLED";
    return false;
  }

  /* 3. 下载校验文件并比对 SHA-256（官方地址） */
  if (progress)
    progress(0, 0, 1); /* phase 1 = 校验中 */
  std::string checksumText;
  if (!detail::httpGet(checksumUrl, &checksumText, error))
  {
    DeleteFileW(widen(installer).c_str());
    return false;
  }

  /* 校验文件下载完再检查一次：用户可能在校验期间点了取消。 */
  if (isCancelled())
  {
    DeleteFileW(widen(installer).c_str());
    if (error) *error = "CANCELLED";
    return false;
  }

  /* 校验文件格式：<hash>  <filename> */
  std::string expected;
  size_t pos = checksumText.find_first_of(" \t\r\n");
  expected = checksumText.substr(0, pos);
  while (!expected.empty() && expected.back() == ' ')
    expected.pop_back();

  std::string actual = sha256OfFile(installer);
  if (expected.empty() || actual != expected)
  {
    DeleteFileW(widen(installer).c_str());
    if (error)
      *error = "安装包校验失败（SHA-256 不匹配）";
    return false;
  }

  /* 最后一道关：校验通过、即将移交给安装器。
     此刻之前取消仍然有效；从这里往下就交给安装脚本，
     再取消也来不及了（UI 侧据此禁用取消按钮）。 */
  if (isCancelled())
  {
    DeleteFileW(widen(installer).c_str());
    if (error) *error = "CANCELLED";
    return false;
  }

  std::string exePath = executablePath();
  if (exePath.empty())
  {
    /* 安装包已下载并校验通过，但走不到安装。不删的话几十 MB
       临时文件永远留在 %TEMP%，每次检查都攒一个。 */
    DeleteFileW(widen(installer).c_str());
    if (error)
      *error = "无法确定当前程序路径";
    return false;
  }

  /* 4. 生成更新脚本：等本进程真正退出 → 静默安装 → 启动新版本 → 自删除。
     为什么不用固定 ping 死等：原来的 `ping -n 3` 只等约 3 秒，若本进程
     （主程序）这时还没退，安装程序会因文件被占用静默失败——这正是
     「下载完不自动安装」的根因。改成按 PID 的单次可信等待判定。

     不变量（#28 #44，对脚本的每一条执行路径都成立）：
     `start` 仅当同时满足 ① 等待判定返回精确 0——PowerShell
     GetProcessById 把「进程不存在」（ArgumentException → 0，即已退出）
     与「查询异常」（其他异常 → 1，失败不装）严格分开；WaitForExit
     (60000) 仅在确认退出时返回 0，超时仍存活返回 1；PowerShell 启动
     失败（如 9009）也是非 0，fail-closed 不装；② 安装器退出码精确为
     0（动态 `if errorlevel 1` + `if not errorlevel 0` 两行：拦正非零
     与负数——cmd 的 if errorlevel 是有符号比较；不读 `%errorlevel%`
     字符串，避免被继承的同名 ERRORLEVEL 环境变量覆盖）；③ 原入口
     exePath 此刻存在于磁盘。任一不成立——超时/异常不进入安装，安装
     非零或入口缺失不启动——一律跳到 :cleanup。清理范围与改动前完全
     一致：仍只删安装包与脚本自身两条 del，不新增任何删除动作；
     下载与 SHA-256 校验逻辑不变。 */
  std::string batchPath = tempDir + "\\TuPigVNC-update.cmd";
  DWORD selfPid = GetCurrentProcessId();

  /* 安装日志目录：安装根目录下的 logs\（和运行日志同处）。
     exePath 形如 <app>\bin\TuPigVNC.exe，取两级父目录即安装根。 */
  std::string appLogDir;
  /* 安装根目录：exePath 取两级父目录。
     ⚠️ 必须显式传给安装器（/DIR），不能依赖注册表。
     原因（#56 真实故障，2026-12-19）：Inno Setup 在**升级**时优先读注册表
     里同一 AppId 的 InstallLocation，而不是脚本里的 DefaultDirName。
     而我们的安装包没有显式 AppId，用的是 Inno 默认值 TuPigVNC_is1——
     所有版本共用一个注册项。于是任何一次「装到别的目录」的安装
     （CI 的冒烟测试装到 $RUNNER_TEMP、本地装到临时目录做验证）
     都会把注册表的 InstallLocation 改写到那个目录；
     之后真实用户点更新，安装器就跟着注册表装到那个目录去了——
     安装「成功」（退出码 0），但用户的原安装目录纹丝不动。
     显式传 /DIR 后，升级永远装到「程序自己所在目录」，
     注册表被谁污染都不影响。 */
  std::string appRootDir;
  {
    const size_t binPos = exePath.find_last_of("\\/");
    if (binPos != std::string::npos) {
      const std::string binDir = exePath.substr(0, binPos);
      const size_t appPos = binDir.find_last_of("\\/");
      if (appPos != std::string::npos) {
        appRootDir = binDir.substr(0, appPos);
        appLogDir = appRootDir + "\\logs";
      }
    }
    /* 不变量（#56，可判定）：**取不到安装根目录时必须失败，不许兜底**。
       2026-12-21 修：原来这里写的是「appRootDir 为空就兜底成 tempDir，
       至少别让 /DIR 变成空串」。那个兜底比失败更糟——
       它会让更新把程序装进 %TEMP%，而 %TEMP% 会被系统清理：
         · 安装器退出码 0（用户看到「安装成功」）
         · 原安装目录纹丝不动（重启还是旧版）
         · 新装的程序在临时目录里，过几天被系统删掉
       这正是 #56「点更新后版本升不上去、重开仍是旧版」的一类成因。
       exePath 形如 <app>\bin\TuPigVNC.exe，正常情况一定能取到两级父目录；
       取不到说明路径本身异常，此时**不装**比装错地方安全。 */
    if (appRootDir.empty())
    {
      DeleteFileW(widen(installer).c_str());
      if (error)
        *error = "无法确定安装目录（程序不在 <安装根>\\bin\\ 下），已放弃本次更新";
      return false;
    }
    if (appLogDir.empty()) {
      /* 只在日志目录取不到时兜底——日志写临时目录无害，
         和「装到临时目录」性质完全不同。 */
      appLogDir = tempDir;
    }
  }
  std::string script;
  script += "@echo off\r\n";
  /* 脚本以 UTF-8 写入，先切到 65001 代码页，中文路径才不会被 cmd 打乱 */
  script += "chcp 65001 >nul\r\n";
  script += "setlocal\r\n";
  /* 单次可信等待判定：等本进程退出，上限 60 秒。命令为固定模板，
     仅插入数值 PID——不含路径、不做字符串拼接、不生成 ps1 文件。
     0 = 确认退出（进程不存在或已退出）；非 0 = 超时/查询异常/启动
     失败 → 不装。取代旧的两次 tasklist 方案：那次在「第一次查询失败、
     第二次查询成功且 PID 仍在」时返回 0，会把未退出误判成已退出。 */
  script += "powershell -NoProfile -NonInteractive -Command "
            "\"try{$p=[Diagnostics.Process]::GetProcessById(" +
            std::to_string(selfPid) +
            ")}catch [ArgumentException]{exit 0}catch{exit 1};"
            "if($p.HasExited){exit 0};"
            "if($p.WaitForExit(60000)){exit 0}else{exit 1}\"\r\n";
  /* fail-closed：等待判定非 0（正数或负数）一律不装，跳清理。
     紧跟判定行，中间不插任何改 errorlevel 的命令；用动态 if errorlevel，
     不读 %errorlevel%（继承的同名环境变量会覆盖它）。 */
  script += "if errorlevel 1 goto cleanup\r\n";
  script += "if not errorlevel 0 goto cleanup\r\n";
  /* 确认退出后的短暂缓冲，再移交安装器。 */
  script += "ping 127.0.0.1 -n 2 >nul\r\n";
  /* 日志目录可能还不存在（全新安装时 logs 由安装器创建），先建出来，
     否则 /LOG 写不进去，等于白加。失败不影响安装。 */
  script += "if not exist \"" + appLogDir + "\" mkdir \"" + appLogDir + "\" 2>nul\r\n";
  /* 静默安装。

     /CLOSEAPPLICATIONS：安装器自动关掉占用文件的旧程序（脚本已经等本进程
     退出了，但被控端 TuPigVNCServer.exe 可能还在跑）。不带这个参数时，
     文件被占用会让静默安装失败，而用户看不到任何提示。

     /LOG：把安装过程写进安装目录的 logs\install.log。**这条必须带**——
     1.1.49 及更早版本的注释里写着「/LOG 记安装日志」，实际命令行并没有，
     结果用户升级失败时我们手上一条证据都没有，只能靠猜（#56）。 */
  /* 不变量（#56，可判定）：**安装失败必须留下可查的证据**。
     1.1.49 的脚本无论安装成功还是失败都无条件 start 原入口，然后删掉
     安装包和脚本——失败时用户看到的是「程序重启了但版本没变」，
     而现场被删得干干净净，我们和用户都无从判断卡在哪一步。

     现在把安装器退出码写进安装目录的 logs\update-result.txt，
     成功和失败都写；脚本自身被删不影响这个文件。

     ⚠️ 必须 **call + 另起一行 set** 才能拿到安装器的真实退出码。
     这两条各有各的用处，别只做一半：

     ① **必须分行**（这是关键）：批处理里的 %errorlevel% 在**整行解析时
        就被展开**了。如果把 call 和 set 写在同一行：
            call "安装器.exe" ... & set "_rc=%errorlevel%"
        %errorlevel% 展开的是**这一行开始时**的值（实测恒为 0），
        不是安装器的退出码。写成两行：
            call "安装器.exe" ...
            set "_rc=%errorlevel%"
        第二行单独解析，此时 errorlevel 已经是安装器的真实退出码
        （实测 0/1/5/7 全部正确）。

     ② **加 call**：让 cmd 在调用后把控制权交回当前批处理，
        否则同一个批处理里的 exe 调用结束后不会继续往下走。

     ⚠️ 之前的注释写的是「不加 call 会拿到 echo 的 216」，那个结论来自
     错误的夹具（把文本文件当 exe 跑）。2026-12-18 用真 exe
     （cmd.exe /c exit 7）重新做了对照实验，真相是上面 ①：
        同一行 call+set  → 拿到 0（错）
        分行 call、set    → 拿到 7（对） */
  script += "call \"" + installer +
            "\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS "
            "/DIR=\"" + appRootDir + "\" "
            "/LOG=\"" + appLogDir + "\\\\install.log\" /SP-\r\n";
  script += "set \"_rc=%errorlevel%\"\r\n";
  script += "> \"" + appLogDir +
            "\\\\update-result.txt\" echo INSTALL_EXIT=%_rc%\r\n";
  script += ">> \"" + appLogDir +
            "\\\\update-result.txt\" echo INSTALL_TIME=%DATE% %TIME%\r\n";
  /* #28：安装器退出码精确为 0 才继续。用 %_rc% 而不是再读 %errorlevel%——
     后者已经被上面的 echo/set 改写了。 */
  /* 所有终态（启动成功、安装失败、入口缺失、等待超时/异常）汇合到此。
     成功才删安装包；失败时**保留**它——留着才能重试，也留着当证据。
     （1.1.49 无条件删，失败时现场全没，用户既不能重试我们也没法查。）

     用一个显式变量记录结果，不能靠 goto 之后的 errorlevel——中间任何
     命令都可能改写它（这正是之前负退出码漏判的同类坑）。 */
  script += "set \"_tupig_ok=0\"\r\n";
  script += "if %_rc% neq 0 goto cleanup\r\n";
  script += "if not exist \"" + exePath + "\" goto cleanup\r\n";
  script += "set \"_tupig_ok=1\"\r\n";
  /* 不变量（#56，可判定）：**更新装完后新程序必须可见**。
     2026-12-21 实测踩到（猪哥：「自动安装之后没有自动重启」）：
     脚本本身是 SW_HIDE 启动的（见下面 ShellExecuteExW 的 sei.nShow），
     而 `start "" "<exe>"` **会继承父进程的窗口显示状态** ——
     新程序进程确实起来了（实测两个 PID 都是脚本拉起的、父进程已退出），
     但窗口是隐藏的，用户看到的是「程序没了、也没重启」。

     修法：`start` 命令显式带 `/NORMAL` 开关，强制新进程用正常窗口
     显示，不继承父进程的 SW_HIDE。cmd 的 start 语法：
         start ["标题"] [/D 路径] [/MIN|/MAX|/NORMAL] 程序
     `/NORMAL` 就是「用正常窗口」，与父进程的显示状态解耦。 */
  script += "start \"\" /D \"" + appRootDir + "\" /NORMAL \"" + exePath + "\"\r\n";
  script += ":cleanup\r\n";
  script += "timeout /t 2 /nobreak >nul\r\n";
  script += "if \"%_tupig_ok%\"==\"1\" del /f /q \"" + installer + "\" 2>nul\r\n";
  script += "del /f /q \"%~f0\" 2>nul\r\n";

  FILE* file = _wfopen(widen(batchPath).c_str(), L"wb");
  if (!file)
  {
    /* 脚本建不出来就装不了，安装包留着没用。 */
    DeleteFileW(widen(installer).c_str());
    if (error)
      *error = "无法创建更新脚本";
    return false;
  }
  fwrite(script.data(), 1, script.size(), file);
  fclose(file);

  /* 5. 以隐藏窗口启动更新脚本 */
  if (progress)
    progress(0, 0, 2); /* phase 2 = 安装启动中 */
  std::wstring wbatch = widen(batchPath);
  SHELLEXECUTEINFOW sei = {};
  sei.cbSize = sizeof(sei);
  sei.fMask = SEE_MASK_NOASYNC | SEE_MASK_NOCLOSEPROCESS;

  /* 不变量（#56，可判定）：**不预先提升脚本权限**。

     为什么不直接用 lpVerb="runas"（2026-12-18 审计推翻的方案）：
     ① Inno 安装包 manifest 固定 asInvoker，Setup 在需要管理员权限时
        **会自行请求**（third_party/innosetup/whatsnew.htm:122-124 明确写了
        「If Setup didn't have to request administrative privileges…」），
        外层再提权是多余的一层；
     ② runas 提权的是整个脚本，脚本里最后 `start` 启动的**主程序
        会继承管理员权限**——普通客户端长期以管理员身份运行，权限暴露
        面反而变大，这是拿安全问题换功能问题；
     ③ 安装包和脚本都在普通用户可写的临时目录，提权后从该路径执行
        存在替换窗口（哈希只在提权前校验过）。

     真正的修复是让失败**可见、可查**，而不是猜权限：
     - 安装命令加 /LOG，失败时安装器自己写下过程；
     - 脚本把安装器退出码写进同目录的 update-result.txt；
     - 提权由安装器自己按需申请，用户会看到系统授权框。

     这里保持 lpVerb="open"（与 1.1.49 相同），把判断责任交回给
     安装器——它比我们更清楚当前权限够不够。 */
  sei.lpVerb = L"open";
  sei.lpFile = wbatch.c_str();
  sei.nShow = SW_HIDE;
  if (!ShellExecuteExW(&sei))
  {
    /* 更新脚本没启动，安装包和脚本都是垃圾，一起清掉。 */
    DeleteFileW(widen(installer).c_str());
    DeleteFileW(wbatch.c_str());
    if (error)
      *error = "无法启动更新程序";
    return false;
  }
  /* 释放句柄：我们不需要等脚本结束（脚本自己会等本进程退出）。 */
  if (sei.hProcess != nullptr)
    CloseHandle(sei.hProcess);
  return true;
}

} // namespace core

#endif // _WIN32
