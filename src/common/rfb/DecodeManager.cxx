/* Copyright 2015 Pierre Ossman for Cendio AB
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

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#include <assert.h>
#include <string.h>

#include <core/LogWriter.h>
#include <core/Region.h>
#include <core/i18n.h>
#include <core/string.h>

#include <rfb/CConnection.h>
#include <rfb/DecodeManager.h>
#include <rfb/Decoder.h>
#include <rfb/Exception.h>

#include <rdr/MemOutStream.h>

using namespace rfb;

static core::LogWriter vlog("DecodeManager");

DecodeManager::DecodeManager(CConnection *conn_) :
  conn(conn_), partialEntry(nullptr), threadException(nullptr)
{
  size_t cpuCount;

  memset(decoders, 0, sizeof(decoders));

  memset(stats, 0, sizeof(stats));

  cpuCount = std::thread::hardware_concurrency();
  if (cpuCount == 0) {
    vlog.error(_("Unable to determine the number of CPU cores on this system"));
    cpuCount = 1;
  } else {
    vlog.info(_("Detected %d CPU core(s)"), (int)cpuCount);
// 线程开得比这个还多没意义，只是白白浪费 CPU 抢锁
    if (cpuCount > 4)
      cpuCount = 4;
  }

  vlog.info(_("Creating %d decoder thread(s)"), (int)cpuCount);

  while (cpuCount--) {
// 队列的容量开成工作线程数的两倍，
// 免得它们卡住
    freeBuffers.push_back(new rdr::MemOutStream());
    freeBuffers.push_back(new rdr::MemOutStream());

    threads.push_back(new DecodeThread(this));
  }
}

DecodeManager::~DecodeManager()
{
  logStats();

  while (!threads.empty()) {
    delete threads.back();
    threads.pop_back();
  }

  while (!freeBuffers.empty()) {
    delete freeBuffers.back();
    freeBuffers.pop_back();
  }

  for (Decoder* decoder : decoders)
    delete decoder;

  delete partialEntry;
}

bool DecodeManager::decodeRect(const core::Rect& r, int encoding,
                               ModifiablePixelBuffer* pb)
{
  int equiv;

  assert(pb != nullptr);

  if (partialEntry == nullptr) {
    Decoder *decoder;
    rdr::MemOutStream *bufferStream;

    if (!Decoder::supported(encoding)) {
      vlog.error(_("Unknown encoding %d"), encoding);
      throw protocol_error(_("Unknown encoding"));
    }

    if (!decoders[encoding]) {
      decoders[encoding] = Decoder::createDecoder(encoding);
      if (!decoders[encoding]) {
        vlog.error(_("Unknown encoding %d"), encoding);
        throw protocol_error(_("Unknown encoding"));
      }
    }

    decoder = decoders[encoding];

    // 等一个可用的内存缓冲
    std::unique_lock<std::mutex> lock(queueMutex);

    // FIXME: 是不是该先返回，让别的事情跑起来？
    while (freeBuffers.empty())
      producerCond.wait(lock);

    // 先别把这个缓冲取走，因为不确定一轮能不能填完
    bufferStream = freeBuffers.front();
    bufferStream->clear();

    lock.unlock();

    partialEntry = new QueueEntry();

    partialEntry->active = false;
    partialEntry->rect = r;
    partialEntry->encoding = encoding;
    partialEntry->decoder = decoder;
    partialEntry->server = &conn->server;
    partialEntry->pb = pb;
    partialEntry->bufferStream = bufferStream;

    beforePos = conn->getInStream()->pos();
  } else {
    assert(partialEntry->rect == r);
    assert(partialEntry->encoding == encoding);
    assert(partialEntry->pb == pb);
  }

    // 先看看有没有线程出了岔子
  throwThreadException();

    // 读这个矩形
  if (!partialEntry->decoder->readRect(
        partialEntry->rect, conn->getInStream(), conn->server,
        partialEntry->bufferStream))
    return false;

  partialEntry->decoder->getAffectedRegion(
    r, partialEntry->bufferStream->data(),
    partialEntry->bufferStream->length(), conn->server,
    &partialEntry->affectedRegion);

  stats[encoding].rects++;
  stats[encoding].bytes += 12 + conn->getInStream()->pos() - beforePos;
  stats[encoding].pixels += r.area();
  equiv = 12 + r.area() * (conn->server.pf().bpp/8);
  stats[encoding].equivalent += equiv;

    // 然后试着放进队列

  std::unique_lock<std::mutex> lock(queueMutex);

    // 工作线程是往队尾加的，所以可以放心假定队头还是同一个缓冲
  freeBuffers.pop_front();

  workQueue.push_back(partialEntry);
  partialEntry = nullptr;

    // 只往队列里放了一条，所以唤醒一个线程就够了
  consumerCond.notify_one();

  lock.unlock();

  return true;
}

void DecodeManager::flush()
{
  std::unique_lock<std::mutex> lock(queueMutex);

  while (!workQueue.empty())
    producerCond.wait(lock);

  lock.unlock();

  throwThreadException();
}

void DecodeManager::logStats()
{
  size_t i;

  unsigned rects;
  unsigned long long pixels, bytes, equivalent;

  double ratio;

  rects = 0;
  pixels = bytes = equivalent = 0;

  for (i = 0;i < (sizeof(stats)/sizeof(stats[0]));i++) {
    // 这个类到底干活了吗？
    if (stats[i].rects == 0)
      continue;

    rects += stats[i].rects;
    pixels += stats[i].pixels;
    bytes += stats[i].bytes;
    equivalent += stats[i].equivalent;

    ratio = (double)stats[i].equivalent / stats[i].bytes;

    vlog.info("    %s: %s, %s", encodingName(i),
              // TRANSLATORS: Will get a SI prefix before (k/M/G/...)
              core::siPrefix(stats[i].rects, _("rects")).c_str(),
              // TRANSLATORS: Will get a SI prefix before (k/M/G/...)
              core::siPrefix(stats[i].pixels, _("pixels")).c_str());
    vlog.info("    %*s  %s (1:%g %s)",
              (int)strlen(encodingName(i)), "",
              // TRANSLATORS: Short form of bytes
              core::iecPrefix(stats[i].bytes, _("B")).c_str(),
              ratio, _("ratio"));
  }

  ratio = (double)equivalent / bytes;

  vlog.info("  %s %s, %s", _("Total:"),
            // TRANSLATORS: Will get a SI prefix before (k/M/G/...)
            core::siPrefix(rects, _("rects")).c_str(),
            // TRANSLATORS: Will get a SI prefix before (k/M/G/...)
            core::siPrefix(pixels, _("pixels")).c_str());
  vlog.info("  %*s %s (1:%g %s)",
            (int)strlen(_("Total:")), "",
            // TRANSLATORS: Short form of bytes
            core::iecPrefix(bytes, _("B")).c_str(),
            ratio, _("ratio"));
}

void DecodeManager::setThreadException()
{
  const std::lock_guard<std::mutex> lock(queueMutex);

  if (threadException)
    return;

  threadException = std::current_exception();
}

void DecodeManager::throwThreadException()
{
  const std::lock_guard<std::mutex> lock(queueMutex);

  if (!threadException)
    return;

  try {
    std::rethrow_exception(threadException);
  } catch (...) {
    threadException = nullptr;
    throw;
  }
}

DecodeManager::DecodeThread::DecodeThread(DecodeManager* manager_)
  : manager(manager_), thread(nullptr), stopRequested(false)
{
  start();
}

DecodeManager::DecodeThread::~DecodeThread()
{
  stop();
  if (thread != nullptr) {
    thread->join();
    delete thread;
  }
}

void DecodeManager::DecodeThread::start()
{
  assert(thread == nullptr);

  thread = new std::thread(&DecodeThread::worker, this);
}

void DecodeManager::DecodeThread::stop()
{
  const std::lock_guard<std::mutex> lock(manager->queueMutex);

  if (thread == nullptr)
    return;

  stopRequested = true;

    // 没法只唤醒这一个线程，那就全叫醒
  manager->consumerCond.notify_all();
}

void DecodeManager::DecodeThread::worker()
{
  std::unique_lock<std::mutex> lock(manager->queueMutex);

  while (!stopRequested) {
    DecodeManager::QueueEntry *entry;

    // 在任务队列里找一个空位
    entry = findEntry();
    if (entry == nullptr) {
    // 等着再试一次
      manager->consumerCond.wait(lock);
      continue;
    }

    // 这个归我们了
    entry->active = true;

    lock.unlock();

    // 干正事：解码
    try {
      entry->decoder->decodeRect(entry->rect, entry->bufferStream->data(),
                                 entry->bufferStream->length(),
                                 *entry->server, entry->pb);
    } catch (std::exception& e) {
      manager->setThreadException();
    } catch(...) {
      assert(false);
    }

    lock.lock();

    // 把这一条从队列里摘掉，把内存缓冲还回去
    manager->freeBuffers.push_back(entry->bufferStream);
    manager->workQueue.remove(entry);
    delete entry;

    // 唤醒主线程，它可能正在等内存缓冲
    manager->producerCond.notify_one();
    // 这个矩形之前可能一直卡着别的矩形，所以把
    // 所有工作线程都叫醒
    if (manager->workQueue.size() > 1)
      manager->consumerCond.notify_all();
  }
}

DecodeManager::QueueEntry* DecodeManager::DecodeThread::findEntry()
{
  core::Region lockedRegion;

  if (manager->workQueue.empty())
    return nullptr;

  if (!manager->workQueue.front()->active)
    return manager->workQueue.front();

  for (DecodeManager::QueueEntry* entry : manager->workQueue) {
    // 另一个线程正在弄这块？
    if (entry->active)
      goto next;

    // 如果是有序解码器，得保证这是队列里那个解码器的第一个矩形
    if (entry->decoder->flags & DecoderOrdered) {
      for (DecodeManager::QueueEntry* entry2 : manager->workQueue) {
        if (entry2 == entry)
          break;
        if (entry->encoding == entry2->encoding)
          goto next;
      }
    }

    // 部分有序的解码器，必须对每一对矩形都问一遍
    if (entry->decoder->flags & DecoderPartiallyOrdered) {
      for (DecodeManager::QueueEntry* entry2 : manager->workQueue) {
        if (entry2 == entry)
          break;
        if (entry->encoding != entry2->encoding)
          continue;
        if (entry->decoder->doRectsConflict(entry->rect,
                                            entry->bufferStream->data(),
                                            entry->bufferStream->length(),
                                            entry2->rect,
                                            entry2->bufferStream->data(),
                                            entry2->bufferStream->length(),
                                            *entry->server))
          goto next;
      }
    }

    // 检查和前面的矩形有没有重叠
    if (!lockedRegion.intersect(entry->affectedRegion).is_empty())
      goto next;

    return entry;

next:
    lockedRegion.assign_union(entry->affectedRegion);
  }

  return nullptr;
}
