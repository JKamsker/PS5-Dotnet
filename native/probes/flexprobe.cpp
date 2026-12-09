// Why does raw mmap stop at ~2.1 GiB when PS5LM's payload mallocs 6.25 GiB on the same firmware?
// Compare three allocators in 256 MiB steps, capped at CAP (well below PS5LM's ~6 GiB home-screen freeze),
// touching one byte per 16 KiB page so the numbers are real commits, and release after each method.
// Also reads the CPU affinity mask (PS5LM: payloads get only CPUs 9,11,13,14,15).
// Report on :5092 for 45 s, then _exit.
#include <arpa/inet.h>
#include <errno.h>
#include <netinet/in.h>
#include <pthread.h>
#include <pthread_np.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/cpuset.h>
#include <sys/mman.h>
#include <sys/select.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>

#include <string>

#include <ps5/klog.h>

extern "C" {
int sceKernelMapFlexibleMemory(void** addrInOut, size_t len, int prot, int flags);
int sceKernelAvailableFlexibleMemorySize(size_t* sizeOut);
}

static const size_t MiB = 1ULL << 20;
static const size_t STEP = 256 * MiB;
static const size_t CAP = 4096 * MiB;
static const int MAX_STEPS = (int)(CAP / STEP);

static std::string g_report;
static void out(const char* fmt, ...) {
  char line[512];
  va_list ap;
  va_start(ap, fmt);
  vsnprintf(line, sizeof line, fmt, ap);
  va_end(ap);
  g_report += line;
  g_report += "\n";
  klog_printf("[flexprobe] %s\n", line);
}

static void touch(void* p, size_t len) {
  for (size_t o = 0; o < len; o += 16384) ((volatile char*)p)[o] = 1;
}

static size_t flex_avail() {
  size_t f = 0;
  sceKernelAvailableFlexibleMemorySize(&f);
  return f / MiB;
}

enum Method { RAW_MMAP, MALLOC, SCE_FLEX };
static const char* kNames[] = {"raw mmap(MAP_ANON)", "malloc", "sceKernelMapFlexibleMemory"};

static void measure(Method m) {
  void* blocks[64] = {};
  int n = 0, err = 0;
  uintptr_t lo = UINTPTR_MAX, hi = 0;
  for (; n < MAX_STEPS; n++) {
    void* p = nullptr;
    if (m == RAW_MMAP) {
      p = mmap(nullptr, STEP, PROT_READ | PROT_WRITE, MAP_ANON | MAP_PRIVATE, -1, 0);
      if (p == MAP_FAILED) { p = nullptr; err = errno; }
    } else if (m == MALLOC) {
      p = malloc(STEP);
      if (!p) err = errno;
    } else {
      int r = sceKernelMapFlexibleMemory(&p, STEP, PROT_READ | PROT_WRITE, 0);
      if (r != 0) { p = nullptr; err = r; }
    }
    if (!p) break;
    touch(p, STEP);
    blocks[n] = p;
    if ((uintptr_t)p < lo) lo = (uintptr_t)p;
    if ((uintptr_t)p > hi) hi = (uintptr_t)p;
  }
  size_t availHeld = flex_avail();
  for (int i = 0; i < n; i++) {
    if (m == MALLOC) free(blocks[i]);
    else munmap(blocks[i], STEP);
  }
  out("%-28s %5zu MiB%s  stop=0x%x  addrs %p..%p  flex_avail while held=%zu MiB", kNames[m], n * STEP / MiB,
      n == MAX_STEPS ? " (hit cap)" : "", err, (void*)lo, (void*)hi, availHeld);
}

static void affinity() {
  cpuset_t set;
  CPU_ZERO(&set);
  int r1 = cpuset_getaffinity(CPU_LEVEL_WHICH, CPU_WHICH_PID, getpid(), sizeof set, &set);
  int c1 = r1 == 0 ? CPU_COUNT(&set) : -1;
  unsigned mask = 0;
  for (int i = 0; i < 16; i++) if (r1 == 0 && CPU_ISSET(i, &set)) mask |= 1u << i;
  cpuset_t tset;
  CPU_ZERO(&tset);
  int r2 = pthread_getaffinity_np(pthread_self(), sizeof tset, &tset);
  out("affinity: pid ret=%d errno=%d cpus=%d mask=0x%04x | thread ret=%d cpus=%d | sysconf=%ld", r1, r1 ? errno : 0,
      c1, mask, r2, r2 == 0 ? CPU_COUNT(&tset) : -1, sysconf(_SC_NPROCESSORS_ONLN));
}

static void serve(int port, int seconds) {
  int ls = socket(AF_INET, SOCK_STREAM, 0);
  int one = 1;
  setsockopt(ls, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
  sockaddr_in a = {};
  a.sin_family = AF_INET;
  a.sin_port = htons(port);
  if (bind(ls, (sockaddr*)&a, sizeof a) || listen(ls, 8)) return;
  time_t end = time(nullptr) + seconds;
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
  out("flexprobe v1, step %zu MiB, cap %zu MiB, pages touched", STEP / MiB, CAP / MiB);
  out("flex_avail at start=%zu MiB", flex_avail());
  affinity();
  measure(RAW_MMAP);
  measure(MALLOC);
  measure(SCE_FLEX);
  out("flex_avail at end=%zu MiB", flex_avail());
  out("END");
  serve(5092, 45);
  _exit(0);
}
