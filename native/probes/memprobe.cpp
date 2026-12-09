// Memory probe: how much can a payload get, and from which pool?
//  - pool sizes before/after (available direct memory, available flexible memory)
//  - plain mmap ceiling WITHOUT touching (bisect), so the shared system pool is not drained
//  - direct memory: allocate + map RW in 256 MiB chunks up to DMEM_CAP, touch one byte per 64 KiB, release
//  - after mapping direct memory, is plain mmap still possible (do the pools interact)?
// Small system-pool footprint on purpose: capprobe v2 pushed the system FMEM pool to ~29 MiB free.
// Report on :5091 for SERVE_SECONDS, then _exit.
#include <arpa/inet.h>
#include <errno.h>
#include <netinet/in.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/select.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>

#include <string>

#include <ps5/klog.h>

extern "C" {
size_t sceKernelGetDirectMemorySize(void);
int sceKernelAvailableDirectMemorySize(off_t start, off_t end, size_t alignment, off_t* startOut, size_t* sizeOut);
int sceKernelAvailableFlexibleMemorySize(size_t* sizeOut);
int sceKernelAllocateDirectMemory(off_t searchStart, off_t searchEnd, size_t len, size_t alignment, int memoryType,
                                  off_t* physAddrOut);
int sceKernelMapDirectMemory(void** addr, size_t len, int prot, int flags, off_t directMemoryStart, size_t alignment);
int sceKernelReleaseDirectMemory(off_t start, size_t len);
}

static const int PORT = 5091;
static const int SERVE_SECONDS = 45;
static const int SAMPLES = 12;
static const int SAMPLE_GAP_S = 5;
static const size_t MiB = 1ULL << 20;
static const size_t CHUNK = 256 * MiB;
static const size_t DMEM_CAP = 10ULL << 30;  // stop at 10 GiB even if more is free
static const size_t MAX_CHUNKS = DMEM_CAP / CHUNK;

static std::string g_report;
static void out(const char* fmt, ...) {
  char line[512];
  va_list ap;
  va_start(ap, fmt);
  vsnprintf(line, sizeof line, fmt, ap);
  va_end(ap);
  g_report += line;
  g_report += "\n";
  klog_printf("[memprobe] %s\n", line);
}

static void pools(const char* when) {
  off_t start = 0;
  size_t largest = 0, flex = 0;
  int r = sceKernelAvailableDirectMemorySize(0, (off_t)sceKernelGetDirectMemorySize(), 0, &start, &largest);
  sceKernelAvailableFlexibleMemorySize(&flex);
  out("pools[%s]: direct total=%zu MiB, largest free direct block=%zu MiB (ret=0x%x), flexible avail=%zu MiB", when,
      sceKernelGetDirectMemorySize() / MiB, largest / MiB, r, flex / MiB);
}

static size_t mmap_ceiling() {
  const size_t step = 16 * MiB;
  size_t lo = 0, hi = 64ULL << 30;
  while (hi - lo > step) {
    size_t mid = ((lo + hi) / 2) & ~(step - 1);
    void* p = mmap(nullptr, mid, PROT_NONE, MAP_ANON | MAP_PRIVATE, -1, 0);
    if (p != MAP_FAILED) { munmap(p, mid); lo = mid; } else hi = mid;
  }
  return lo;
}

struct Chunk { off_t phys; void* va; };

static void direct_memory_test() {
  Chunk chunks[MAX_CHUNKS] = {};
  size_t n = 0;
  int allocErr = 0, mapErr = 0;
  for (; n < MAX_CHUNKS; n++) {
    off_t phys = 0;
    int r = sceKernelAllocateDirectMemory(0, (off_t)sceKernelGetDirectMemorySize(), CHUNK, 2 * MiB, 0, &phys);
    if (r != 0) { allocErr = r; break; }
    void* va = nullptr;
    r = sceKernelMapDirectMemory(&va, CHUNK, PROT_READ | PROT_WRITE, 0, phys, 2 * MiB);
    if (r != 0) { mapErr = r; sceKernelReleaseDirectMemory(phys, CHUNK); break; }
    for (size_t o = 0; o < CHUNK; o += 64 * 1024) ((volatile char*)va)[o] = (char)o;
    chunks[n] = {phys, va};
  }
  out("direct RW alloc+map+touch: %zu MiB in %zu chunks (cap %zu MiB) stop: alloc=0x%x map=0x%x", n * CHUNK / MiB, n,
      DMEM_CAP / MiB, allocErr, mapErr);
  bool intact = true;
  for (size_t i = 0; i < n && intact; i++)
    for (size_t o = 0; o < CHUNK; o += 64 * 1024)
      if (((volatile char*)chunks[i].va)[o] != (char)o) { intact = false; break; }
  out("direct memory readback: %s", intact ? "PASS" : "FAIL");
  pools("direct memory held");
  out("plain mmap ceiling while direct memory held: %zu MiB", mmap_ceiling() / MiB);
  for (size_t i = 0; i < n; i++) {
    munmap(chunks[i].va, CHUNK);
    sceKernelReleaseDirectMemory(chunks[i].phys, CHUNK);
  }
  pools("after release");
}

// Sum of many 64 MiB PROT_NONE reservations until failure: per-mapping limit or total budget?
static size_t total_ceiling() {
  static void* held[1024];
  size_t n = 0;
  for (; n < 1024; n++) {
    void* p = mmap(nullptr, 64 * MiB, PROT_NONE, MAP_ANON | MAP_PRIVATE, -1, 0);
    if (p == MAP_FAILED) break;
    held[n] = p;
  }
  for (size_t i = 0; i < n; i++) munmap(held[i], 64 * MiB);
  return n * 64;
}

static void sample_series() {
  out("-- %d samples, %ds apart: single-mapping ceiling / sum of 64 MiB reservations / flexible avail --", SAMPLES,
      SAMPLE_GAP_S);
  for (int i = 0; i < SAMPLES; i++) {
    size_t single = mmap_ceiling() / MiB;
    size_t total = total_ceiling();
    size_t flex = 0;
    sceKernelAvailableFlexibleMemorySize(&flex);
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    out("sample %2d t=%lds single=%zu MiB total=%zu MiB flex=%zu MiB", i, (long)ts.tv_sec, single, total, flex / MiB);
    if (i + 1 < SAMPLES) sleep(SAMPLE_GAP_S);
  }
}

static void serve() {
  int ls = socket(AF_INET, SOCK_STREAM, 0);
  int one = 1;
  setsockopt(ls, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
  sockaddr_in a = {};
  a.sin_family = AF_INET;
  a.sin_port = htons(PORT);
  if (bind(ls, (sockaddr*)&a, sizeof a) || listen(ls, 8)) return;
  time_t end = time(nullptr) + SERVE_SECONDS;
  while (time(nullptr) < end) {
    fd_set fs;
    FD_ZERO(&fs);
    FD_SET(ls, &fs);
    timeval tv = {1, 0};
    if (select(ls + 1, &fs, nullptr, nullptr, &tv) <= 0) continue;
    int c = accept(ls, nullptr, nullptr);
    if (c < 0) continue;
    usleep(20000);
    char hdr[128];
    int hl = snprintf(hdr, sizeof hdr, "HTTP/1.1 200 OK\r\nContent-Length: %zu\r\nConnection: close\r\n\r\n",
                      g_report.size());
    send(c, hdr, hl, 0);
    send(c, g_report.data(), g_report.size(), 0);
    close(c);
  }
  close(ls);
}

int main() {
  out("memprobe v2");
  pools("start");
  sample_series();
  if (sceKernelGetDirectMemorySize() > 0) direct_memory_test();
  out("END");
  serve();
  _exit(0);  // capprobe/ctxprobe lingered after returning from main
}
