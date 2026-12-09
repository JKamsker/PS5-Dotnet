// M1 capability probe: checks, inside an ordinary ps5-payload-sdk payload process, the OS
// facilities CoreCLR (and the Mono interpreter fallback) depend on. Every risky test is guarded by
// a SIGSEGV/SIGBUS/SIGILL handler that longjmps back, so one denied capability does not kill the run.
// Results go to klog, to /data/ps5dotnet/capprobe.txt and are served over HTTP on PROBE_PORT
// for SERVE_SECONDS (which doubles as the LAN + kqueue test).
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <pthread_np.h>
#include <setjmp.h>
#include <signal.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>
#include <dirent.h>
#include <dlfcn.h>
#include <link.h>
#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/cpuset.h>
#include <sys/event.h>
#include <sys/mman.h>
#include <sys/resource.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/sysctl.h>
#include <sys/ucontext.h>

#include <atomic>
#include <stdexcept>
#include <string>

#include <ps5/kernel.h>
#include <ps5/klog.h>

#pragma weak dl_iterate_phdr

extern "C" {
int sceKernelJitCreateSharedMemory(const char* name, size_t len, int maxProt, int* fdOut);
int sceKernelJitCreateAliasOfSharedMemory(int fd, int maxProt, int* fdOut);
int sceKernelJitMapSharedMemory(int fd, int prot, void** startOut);
int sceKernelAllocateDirectMemory(off_t searchStart, off_t searchEnd, size_t len, size_t alignment,
                                  int memoryType, off_t* physAddrOut);
int sceKernelMapDirectMemory(void** addr, size_t len, int prot, int flags, off_t directMemoryStart,
                             size_t alignment);
int sceKernelReleaseDirectMemory(off_t start, size_t len);
size_t sceKernelGetDirectMemorySize(void);
int sceKernelAvailableDirectMemorySize(off_t start, off_t end, size_t alignment, off_t* startOut,
                                       size_t* sizeOut);
int sceKernelAvailableFlexibleMemorySize(size_t* sizeOut);
}

static const int PROBE_PORT = 5089;
static const int SERVE_SECONDS = 240;
static const char* OUT_DIR = "/data/ps5dotnet";
static const char* OUT_FILE = "/data/ps5dotnet/capprobe.txt";

// ---------------------------------------------------------------- report buffer
static std::string g_report;

static void out(const char* fmt, ...) {
  char line[1024];
  va_list ap;
  va_start(ap, fmt);
  vsnprintf(line, sizeof line, fmt, ap);
  va_end(ap);
  g_report += line;
  g_report += "\n";
  klog_printf("[capprobe] %s\n", line);
}

#define RESULT(name, ok, fmt, ...) out("%-34s %s  " fmt, name, (ok) ? "PASS" : "FAIL", ##__VA_ARGS__)

// ---------------------------------------------------------------- fault guard
static sigjmp_buf g_jb;
static volatile sig_atomic_t g_armed = 0;
static volatile int g_sig = 0;
static volatile uintptr_t g_fault_addr = 0, g_fault_rip = 0;
static volatile int g_redirect_mode = 0;  // 1 = jump to redirect_target, 2 = skip 2-byte insn
static volatile int g_redirect_hits = 0;
static volatile uintptr_t g_ctx_rsp = 0, g_ctx_rax = 0;

static void redirect_target() { siglongjmp(g_jb, 2); }

static void fault_handler(int sig, siginfo_t* si, void* ctx) {
  ucontext_t* uc = (ucontext_t*)ctx;
  if (!g_armed) {
    signal(sig, SIG_DFL);
    raise(sig);
    return;
  }
  g_sig = sig;
  g_fault_addr = (uintptr_t)si->si_addr;
  g_fault_rip = (uintptr_t)uc->uc_mcontext.mc_rip;
  g_ctx_rsp = (uintptr_t)uc->uc_mcontext.mc_rsp;
  g_ctx_rax = (uintptr_t)uc->uc_mcontext.mc_rax;
  if (g_redirect_mode) {
    // If the kernel ignores our context edits we fault again at the same RIP: bail out after 3.
    if (++g_redirect_hits > 3) siglongjmp(g_jb, 3);
    if (g_redirect_mode == 2) {
      uc->uc_mcontext.mc_rip += 2;  // skip "mov (%rax),%eax" (8b 00)
      uc->uc_mcontext.mc_rax = 0x5150;
      return;
    }
    // What CoreCLR does for NullReferenceException: rewrite the context and return from the handler.
    uintptr_t sp = ((uc->uc_mcontext.mc_rsp - 512) & ~(uintptr_t)15) - 8;
    uc->uc_mcontext.mc_rsp = sp;
    uc->uc_mcontext.mc_rip = (uintptr_t)&redirect_target;
    return;
  }
  siglongjmp(g_jb, 1);
}

static void install_fault_handlers() {
  static char altstack[64 * 1024];
  stack_t ss = {};
  ss.ss_sp = altstack;
  ss.ss_size = sizeof altstack;
  int alt = sigaltstack(&ss, nullptr);
  struct sigaction sa = {};
  sa.sa_sigaction = fault_handler;
  sa.sa_flags = SA_SIGINFO | SA_ONSTACK | SA_NODEFER;
  sigemptyset(&sa.sa_mask);
  int r = sigaction(SIGSEGV, &sa, nullptr) | sigaction(SIGBUS, &sa, nullptr) | sigaction(SIGILL, &sa, nullptr);
  RESULT("signals.sigaltstack", alt == 0, "errno=%d", alt ? errno : 0);
  RESULT("signals.sigaction(SEGV/BUS/ILL)", r == 0, "");
}

// Run fn under the guard. Returns 0 if it completed, otherwise the signal number.
template <typename F>
static int guarded(F fn) {
  g_sig = 0;
  if (sigsetjmp(g_jb, 1) == 0) {
    g_armed = 1;
    fn();
    g_armed = 0;
    return 0;
  }
  g_armed = 0;
  return g_sig ? g_sig : -1;
}

// ---------------------------------------------------------------- code exec helpers
typedef int (*ret_fn)(void);

// mov eax, imm32 ; ret
static void emit_ret_const(void* p, int v) {
  uint8_t* b = (uint8_t*)p;
  b[0] = 0xB8;
  memcpy(b + 1, &v, 4);
  b[5] = 0xC3;
}

// Write via `wr`, execute via `ex`, then patch and execute again (JIT back-patching).
static void exec_check(const char* name, void* wr, void* ex) {
  int got1 = -1, got2 = -1;
  int sig = guarded([&] {
    emit_ret_const(wr, 42);
    got1 = ((ret_fn)ex)();
    emit_ret_const(wr, 1337);
    got2 = ((ret_fn)ex)();
  });
  if (sig)
    RESULT(name, false, "signal %d addr=%p rip=%p", sig, (void*)g_fault_addr, (void*)g_fault_rip);
  else
    RESULT(name, got1 == 42 && got2 == 1337, "ret=%d,%d", got1, got2);
}

static const size_t PAGE = 0x4000;  // PS5 uses 16 KiB pages; mmap rounds anyway

static void test_exec_mmap_rwx() {
  void* p = mmap(nullptr, PAGE, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_ANON | MAP_PRIVATE, -1, 0);
  if (p == MAP_FAILED) { RESULT("jit.mmap(RWX)", false, "mmap errno=%d %s", errno, strerror(errno)); return; }
  exec_check("jit.mmap(RWX)", p, p);
  munmap(p, PAGE);
}

static void test_exec_mprotect(int finalProt, const char* name) {
  void* p = mmap(nullptr, PAGE, PROT_READ | PROT_WRITE, MAP_ANON | MAP_PRIVATE, -1, 0);
  if (p == MAP_FAILED) { RESULT(name, false, "mmap errno=%d", errno); return; }
  emit_ret_const(p, 42);
  if (mprotect(p, PAGE, finalProt) != 0) {
    RESULT(name, false, "mprotect errno=%d %s", errno, strerror(errno));
    munmap(p, PAGE);
    return;
  }
  if (finalProt & PROT_WRITE) {
    exec_check(name, p, p);
  } else {
    int got = -1;
    int sig = guarded([&] { got = ((ret_fn)p)(); });
    if (sig) RESULT(name, false, "signal %d rip=%p", sig, (void*)g_fault_rip);
    else RESULT(name, got == 42, "ret=%d (W^X toggle style)", got);
  }
  munmap(p, PAGE);
}

// CoreCLR's FreeBSD double mapping (minipal/Unix/doublemapping.cpp): shm_open(SHM_ANON) + two views.
static void test_exec_shm_double_map() {
  int fd = shm_open(SHM_ANON, O_RDWR | O_CREAT, S_IRWXU);
  if (fd < 0) { RESULT("jit.shm_double_map", false, "shm_open errno=%d %s", errno, strerror(errno)); return; }
  if (ftruncate(fd, PAGE) != 0) { RESULT("jit.shm_double_map", false, "ftruncate errno=%d", errno); close(fd); return; }
  void* rw = mmap(nullptr, PAGE, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
  void* rx = mmap(nullptr, PAGE, PROT_READ | PROT_EXEC, MAP_SHARED, fd, 0);
  if (rw == MAP_FAILED || rx == MAP_FAILED) {
    RESULT("jit.shm_double_map", false, "mmap rw=%s rx=%s errno=%d %s", rw == MAP_FAILED ? "fail" : "ok",
           rx == MAP_FAILED ? "fail" : "ok", errno, strerror(errno));
  } else {
    exec_check("jit.shm_double_map", rw, rx);
  }
  if (rw != MAP_FAILED) munmap(rw, PAGE);
  if (rx != MAP_FAILED) munmap(rx, PAGE);
  close(fd);
}

// The console's own JIT API (WebKit / PS2-emu style): shared memory + RW alias.
static void test_exec_sce_jit() {
  const size_t len = 0x10000;
  int fd = -1, alias = -1;
  int r = sceKernelJitCreateSharedMemory("capprobe", len, PROT_READ | PROT_WRITE | PROT_EXEC, &fd);
  if (r != 0) { RESULT("jit.sceKernelJit(shared+alias)", false, "CreateSharedMemory=0x%x", r); return; }
  r = sceKernelJitCreateAliasOfSharedMemory(fd, PROT_READ | PROT_WRITE, &alias);
  if (r != 0) { RESULT("jit.sceKernelJit(shared+alias)", false, "CreateAlias=0x%x", r); close(fd); return; }
  void* rx = mmap(nullptr, len, PROT_READ | PROT_EXEC, MAP_SHARED, fd, 0);
  void* rw = mmap(nullptr, len, PROT_READ | PROT_WRITE, MAP_SHARED, alias, 0);
  if (rw == MAP_FAILED || rx == MAP_FAILED) {
    RESULT("jit.sceKernelJit(shared+alias)", false, "mmap rw=%s rx=%s errno=%d", rw == MAP_FAILED ? "fail" : "ok",
           rx == MAP_FAILED ? "fail" : "ok", errno);
  } else {
    exec_check("jit.sceKernelJit(shared+alias)", rw, rx);
  }
  if (rw != MAP_FAILED) munmap(rw, len);
  if (rx != MAP_FAILED) munmap(rx, len);
  close(alias);
  close(fd);
}

// ProsperoEden-style: one direct-memory block mapped RW and RX.
static void test_exec_direct_memory() {
  const size_t len = 0x200000;  // 2 MiB
  off_t phys = 0;
  int r = sceKernelAllocateDirectMemory(0, (off_t)sceKernelGetDirectMemorySize(), len, len, 0 /*WB_ONION*/, &phys);
  if (r != 0) { RESULT("jit.direct_memory_double_map", false, "AllocateDirectMemory=0x%x", r); return; }
  void* rw = nullptr;
  void* rx = nullptr;
  int r1 = sceKernelMapDirectMemory(&rw, len, PROT_READ | PROT_WRITE, 0, phys, len);
  int r2 = sceKernelMapDirectMemory(&rx, len, PROT_READ | PROT_EXEC, 0, phys, len);
  if (r1 || r2) {
    RESULT("jit.direct_memory_double_map", false, "MapDirectMemory rw=0x%x rx=0x%x", r1, r2);
  } else {
    exec_check("jit.direct_memory_double_map", rw, rx);
  }
  if (rw && !r1) munmap(rw, len);
  if (rx && !r2) munmap(rx, len);
  sceKernelReleaseDirectMemory(phys, len);
}

// Jailbreak escape hatch: kernel R/W flips protection on our own pages.
static void test_exec_kernel_mprotect() {
  void* p = mmap(nullptr, PAGE, PROT_READ | PROT_WRITE, MAP_ANON | MAP_PRIVATE, -1, 0);
  if (p == MAP_FAILED) { RESULT("jit.kernel_mprotect(RWX)", false, "mmap errno=%d", errno); return; }
  int r = kernel_mprotect(getpid(), (intptr_t)p, PAGE, PROT_READ | PROT_WRITE | PROT_EXEC);
  if (r != 0) { RESULT("jit.kernel_mprotect(RWX)", false, "kernel_mprotect=%d", r); munmap(p, PAGE); return; }
  exec_check("jit.kernel_mprotect(RWX)", p, p);
  munmap(p, PAGE);
}

static void run_exec_suite(const char* label) {
  out("-- executable memory (%s) --", label);
  test_exec_mmap_rwx();
  test_exec_mprotect(PROT_READ | PROT_EXEC, "jit.mmap(RW)->mprotect(RX)");
  test_exec_mprotect(PROT_READ | PROT_WRITE | PROT_EXEC, "jit.mmap(RW)->mprotect(RWX)");
  test_exec_shm_double_map();
  test_exec_sce_jit();
  test_exec_direct_memory();
}

// ---------------------------------------------------------------- identity / limits
static void test_identity() {
  pid_t pid = getpid();
  out("-- identity --");
  out("pid=%d uid=%d fw=0x%08x authid=0x%016llx", pid, getuid(), kernel_get_fw_version(),
      (unsigned long long)kernel_get_ucred_authid(pid));
  uint8_t caps[16] = {};
  kernel_get_ucred_caps(pid, caps);
  out("caps=%02x%02x%02x%02x%02x%02x%02x%02x%02x%02x%02x%02x%02x%02x%02x%02x", caps[0], caps[1], caps[2], caps[3],
      caps[4], caps[5], caps[6], caps[7], caps[8], caps[9], caps[10], caps[11], caps[12], caps[13], caps[14],
      caps[15]);
  char cwd[512] = "?";
  getcwd(cwd, sizeof cwd);
  out("cwd=%s pagesize=%ld ncpu_onln=%ld", cwd, sysconf(_SC_PAGESIZE), sysconf(_SC_NPROCESSORS_ONLN));
  unsigned long physmem = 0, usermem = 0;
  size_t sz = sizeof physmem;
  sysctlbyname("hw.physmem", &physmem, &sz, nullptr, 0);
  sz = sizeof usermem;
  sysctlbyname("hw.usermem", &usermem, &sz, nullptr, 0);
  size_t flex = 0;
  sceKernelAvailableFlexibleMemorySize(&flex);
  out("hw.physmem=%lu MiB hw.usermem=%lu MiB directmem=%zu MiB flexible_avail=%zu MiB", physmem >> 20,
      usermem >> 20, sceKernelGetDirectMemorySize() >> 20, flex >> 20);
  struct rlimit rl;
  const int res[] = {RLIMIT_STACK, RLIMIT_DATA, RLIMIT_AS, RLIMIT_NOFILE, RLIMIT_MEMLOCK};
  const char* names[] = {"STACK", "DATA", "AS", "NOFILE", "MEMLOCK"};
  for (int i = 0; i < 5; i++) {
    if (getrlimit(res[i], &rl) == 0)
      out("rlimit.%s cur=%lld max=%lld", names[i], (long long)rl.rlim_cur, (long long)rl.rlim_max);
  }
  cpuset_t set;
  CPU_ZERO(&set);
  int ar = cpuset_getaffinity(CPU_LEVEL_WHICH, CPU_WHICH_PID, -1, sizeof set, &set);
  RESULT("sys.cpuset_getaffinity", ar == 0, "cpus=%d", ar == 0 ? CPU_COUNT(&set) : -1);
  char path[1024] = "";
  int mib[4] = {CTL_KERN, KERN_PROC, KERN_PROC_PATHNAME, -1};
  sz = sizeof path;
  int pr = sysctl(mib, 4, path, &sz, nullptr, 0);
  RESULT("sys.kern.proc.pathname", pr == 0, "%s errno=%d", path, pr ? errno : 0);
  extern char** environ;
  int envc = 0;
  for (char** e = environ; e && *e; e++) envc++;
  out("environ entries=%d", envc);
}

// ---------------------------------------------------------------- memory / VA reservation
extern "C" int sceKernelReserveVirtualRange(void** addr, size_t len, int flags, size_t alignment);

static bool try_reserve(unsigned long long s, int extraFlags = 0) {
  void* p = mmap(nullptr, s, PROT_NONE, MAP_ANON | MAP_PRIVATE | extraFlags, -1, 0);
  if (p == MAP_FAILED) return false;
  munmap(p, s);
  return true;
}

static void test_va_limits() {
  out("-- address space --");
  const unsigned long long step = 64ULL << 20;
  unsigned long long lo = 0, hi = 512ULL << 30;  // in bytes, lo ok, hi fails
  while (hi - lo > step) {
    unsigned long long mid = ((lo + hi) / 2) & ~(step - 1);
    if (try_reserve(mid)) lo = mid; else hi = mid;
  }
  out("va.max_single_PROT_NONE_reserve    %llu MiB", lo >> 20);
  unsigned long long rw_lo = 0, rw_hi = 512ULL << 30;
  while (rw_hi - rw_lo > step) {
    unsigned long long mid = ((rw_lo + rw_hi) / 2) & ~(step - 1);
    void* p = mmap(nullptr, mid, PROT_READ | PROT_WRITE, MAP_ANON | MAP_PRIVATE, -1, 0);
    if (p != MAP_FAILED) { munmap(p, mid); rw_lo = mid; } else rw_hi = mid;
  }
  out("va.max_single_RW_untouched_mmap    %llu MiB", rw_lo >> 20);
  // Total: keep grabbing 512 MiB PROT_NONE ranges
  void* held[256] = {};
  int n = 0;
  uintptr_t minA = UINTPTR_MAX, maxA = 0;
  for (; n < 256; n++) {
    void* p = mmap(nullptr, 512ULL << 20, PROT_NONE, MAP_ANON | MAP_PRIVATE, -1, 0);
    if (p == MAP_FAILED) break;
    held[n] = p;
    if ((uintptr_t)p < minA) minA = (uintptr_t)p;
    if ((uintptr_t)p > maxA) maxA = (uintptr_t)p;
  }
  int e = errno;
  for (int i = 0; i < n; i++) munmap(held[i], 512ULL << 20);
  out("va.total_512MiB_PROT_NONE_reserves %d (= %d MiB) stop_errno=%d range=%p..%p", n, n * 512, e, (void*)minA,
      (void*)maxA);
  void* vr = nullptr;
  int r = sceKernelReserveVirtualRange(&vr, 16ULL << 30, 0, 0x10000);
  RESULT("va.sceKernelReserveVirtualRange(16G)", r == 0, "ret=0x%x addr=%p", r, vr);
  if (r == 0) munmap(vr, 16ULL << 30);
  r = sceKernelReserveVirtualRange(&vr, 4ULL << 30, 0, 0x10000);
  RESULT("va.sceKernelReserveVirtualRange(4G)", r == 0, "ret=0x%x addr=%p", r, vr);
  if (r == 0) munmap(vr, 4ULL << 30);
}

static void test_memory() {
  test_va_limits();
  out("-- memory --");
  // CoreCLR regions GC reserves 256 GiB by default (GCRegionRange); smaller is configurable.
  const unsigned long long sizes[] = {256ULL << 30, 64ULL << 30, 16ULL << 30, 4ULL << 30, 1ULL << 30};
  for (unsigned long long s : sizes) {
    void* p = mmap(nullptr, s, PROT_NONE, MAP_ANON | MAP_PRIVATE, -1, 0);
    bool ok = p != MAP_FAILED;
    char name[64];
    snprintf(name, sizeof name, "mem.reserve(PROT_NONE %lluG)", s >> 30);
    if (ok) {
      // commit 64 MiB in the middle and touch it, as the GC would
      char* mid = (char*)p + (s / 2);
      int mr = mprotect(mid, 64 << 20, PROT_READ | PROT_WRITE);
      int sig = mr ? 0 : guarded([&] { for (size_t o = 0; o < (64u << 20); o += 4096) mid[o] = 1; });
      int dn = madvise(mid, 64 << 20, MADV_DONTNEED);
      RESULT(name, mr == 0 && sig == 0, "commit=%s touch_sig=%d madvise=%d", mr ? strerror(errno) : "ok", sig, dn);
      munmap(p, s);
    } else {
      RESULT(name, false, "errno=%d %s", errno, strerror(errno));
    }
  }
  // how much can we actually touch? 1 GiB in 64 MiB chunks
  size_t total = 0;
  void* chunks[16] = {};
  for (int i = 0; i < 16; i++) {
    void* p = mmap(nullptr, 64 << 20, PROT_READ | PROT_WRITE, MAP_ANON | MAP_PRIVATE, -1, 0);
    if (p == MAP_FAILED) break;
    int sig = guarded([&] { memset(p, 0xA5, 64 << 20); });
    chunks[i] = p;
    if (sig) break;
    total += 64 << 20;
  }
  for (void* c : chunks) if (c) munmap(c, 64 << 20);
  RESULT("mem.touch_1GiB", total == (1u << 30), "touched=%zu MiB", total >> 20);
  void* fixed = mmap((void*)0x700000000000ULL, PAGE, PROT_READ | PROT_WRITE, MAP_ANON | MAP_PRIVATE | MAP_FIXED, -1, 0);
  RESULT("mem.mmap(MAP_FIXED hint)", fixed != MAP_FAILED, "addr=%p errno=%d", fixed, fixed == MAP_FAILED ? errno : 0);
  if (fixed != MAP_FAILED) munmap(fixed, PAGE);
}

// ---------------------------------------------------------------- threads / TLS / signals
static thread_local int t_value = 7;
static std::atomic<int> g_tls_ok{0};
static std::atomic<int> g_usr_hits{0};

static void* tls_worker(void* arg) {
  int id = (int)(intptr_t)arg;
  if (t_value != 7) return nullptr;
  t_value = id * 100;
  usleep(20000);
  if (t_value == id * 100) g_tls_ok++;
  return nullptr;
}

static void usr_handler(int, siginfo_t*, void*) { g_usr_hits++; }

static std::atomic<int> g_victim_stop{0};
static void* victim_worker(void*) {
  while (!g_victim_stop.load()) usleep(1000);
  return nullptr;
}

// Fault on a known 2-byte instruction at a known address; report what the handler saw and whether
// edits to the saved context (RIP, RAX) take effect after the handler returns.
extern "C" char probe_fault_insn[];
__attribute__((noinline)) static uintptr_t fault_skip_once() {
  uintptr_t rax = 0;
  __asm__ volatile(
      ".globl probe_fault_insn\n"
      "probe_fault_insn:\n"
      "  movl (%%rax), %%eax\n"
      : "+a"(rax)
      :
      : "memory");
  return rax;
}

static void test_context_edit() {
  // Variant A: skip the faulting instruction and set RAX (minimal context edit).
  g_redirect_mode = 2;
  g_redirect_hits = 0;
  uintptr_t rax = 0;
  int jr = sigsetjmp(g_jb, 1);
  if (jr == 0) {
    g_armed = 1;
    rax = fault_skip_once();
    g_armed = 0;
  }
  g_armed = 0;
  g_redirect_mode = 0;
  RESULT("signals.SEGV ctx edit (skip insn)", jr == 0 && rax == 0x5150,
         "jr=%d rax=0x%lx hits=%d handler_rip=%p insn=%p rsp=%p", jr, (unsigned long)rax, g_redirect_hits,
         (void*)g_fault_rip, (void*)probe_fault_insn, (void*)g_ctx_rsp);

  // Variant B: CoreCLR NullReferenceException style, redirect RIP+RSP to another function.
  g_redirect_mode = 1;
  g_redirect_hits = 0;
  jr = sigsetjmp(g_jb, 1);
  if (jr == 0) {
    g_armed = 1;
    volatile int* np = nullptr;
    (void)*np;
    g_armed = 0;
  }
  g_armed = 0;
  g_redirect_mode = 0;
  RESULT("signals.SEGV ctx redirect (NRE)", jr == 2, "jr=%d(2=ok,3=edits ignored) hits=%d addr=%p", jr,
         g_redirect_hits, (void*)g_fault_addr);
}

static void test_threads() {
  out("-- threads / TLS / signals --");
  pthread_t th[8];
  pthread_attr_t attr;
  pthread_attr_init(&attr);
  pthread_attr_setstacksize(&attr, 1536 * 1024);
  int created = 0;
  for (int i = 0; i < 8; i++)
    if (pthread_create(&th[i], &attr, tls_worker, (void*)(intptr_t)(i + 1)) == 0) created++;
  for (int i = 0; i < created; i++) pthread_join(th[i], nullptr);
  RESULT("thread.create+join(8)", created == 8, "created=%d", created);
  RESULT("thread.thread_local isolation", g_tls_ok.load() == 8 && t_value == 7, "ok=%d main=%d", g_tls_ok.load(),
         t_value);

  pthread_attr_t self;
  void* stackaddr = nullptr;
  size_t stacksize = 0;
  pthread_attr_init(&self);
  int ga = pthread_attr_get_np(pthread_self(), &self);
  if (ga == 0) pthread_attr_getstack(&self, &stackaddr, &stacksize);
  RESULT("thread.pthread_attr_get_np", ga == 0 && stacksize > 0, "stack=%p size=%zu KiB", stackaddr, stacksize >> 10);

  // GC-suspension style: signal another thread with pthread_kill (CoreCLR uses an activation signal).
  struct sigaction sa = {};
  sa.sa_sigaction = usr_handler;
  sa.sa_flags = SA_SIGINFO | SA_RESTART;
  sigemptyset(&sa.sa_mask);
  int signo = SIGRTMIN;
  int sr = sigaction(signo, &sa, nullptr);
  if (sr != 0) { signo = SIGUSR1; sr = sigaction(signo, &sa, nullptr); }
  pthread_t victim;
  pthread_create(&victim, nullptr, victim_worker, nullptr);
  usleep(10000);
  int sent = 0;
  for (int i = 0; i < 5; i++) if (pthread_kill(victim, signo) == 0) { sent++; usleep(5000); }
  usleep(20000);
  g_victim_stop = 1;
  pthread_join(victim, nullptr);
  RESULT("signals.pthread_kill(activation)", sent == 5 && g_usr_hits.load() == 5, "signo=%d sent=%d hits=%d", signo,
         sent, g_usr_hits.load());

  test_context_edit();
}

// ---------------------------------------------------------------- C++ exceptions / unwind
static int dl_count = 0, dl_ehframe = 0;
static int dl_cb(struct dl_phdr_info* info, size_t, void*) {
  dl_count++;
  for (int i = 0; i < info->dlpi_phnum; i++)
    if (info->dlpi_phdr[i].p_type == PT_GNU_EH_FRAME) { dl_ehframe++; break; }
  return 0;
}

__attribute__((noinline)) static void thrower(int depth) {
  if (depth == 0) throw std::runtime_error("deep");
  thrower(depth - 1);
}

static void test_exceptions() {
  out("-- exceptions / unwind / modules --");
  bool caught = false;
  try { thrower(20); } catch (const std::exception& e) { caught = strcmp(e.what(), "deep") == 0; }
  RESULT("cxx.throw/catch(20 frames)", caught, "");
  if (&dl_iterate_phdr) dl_iterate_phdr(dl_cb, nullptr);
  RESULT("dl_iterate_phdr", dl_count > 0, "linked=%s modules=%d with_eh_frame_hdr=%d", &dl_iterate_phdr ? "yes" : "no(SDK lacks it)", dl_count, dl_ehframe);
  Dl_info di = {};
  int da = dladdr((void*)&thrower, &di);
  RESULT("dladdr(self)", da != 0, "fname=%s base=%p", di.dli_fname ? di.dli_fname : "-", di.dli_fbase);
  void* h = dlopen("libSceRandom.sprx", RTLD_LAZY);
  RESULT("dlopen(system sprx)", h != nullptr, "%s", h ? "ok" : dlerror());
}

// ---------------------------------------------------------------- files / time / entropy
static void test_files_time() {
  out("-- files / time / entropy --");
  mkdir(OUT_DIR, 0777);
  const char* a = "/data/ps5dotnet/probe.a";
  const char* b = "/data/ps5dotnet/probe.b";
  int fd = open(a, O_CREAT | O_TRUNC | O_RDWR, 0644);
  bool ok = fd >= 0 && write(fd, "hello", 5) == 5 && fsync(fd) == 0;
  if (fd >= 0) close(fd);
  ok = ok && rename(a, b) == 0;
  struct stat st = {};
  ok = ok && stat(b, &st) == 0 && st.st_size == 5;
  char buf[8] = {};
  fd = open(b, O_RDONLY);
  ok = ok && fd >= 0 && read(fd, buf, 5) == 5 && memcmp(buf, "hello", 5) == 0;
  if (fd >= 0) close(fd);
  int entries = 0;
  if (DIR* d = opendir(OUT_DIR)) { while (readdir(d)) entries++; closedir(d); }
  ok = ok && unlink(b) == 0 && entries > 0;
  RESULT("fs.create/write/rename/stat/read/unlink", ok, "dir_entries=%d errno=%d", entries, ok ? 0 : errno);
  char rp[1024];
  RESULT("fs.realpath", realpath("/data/../data/ps5dotnet", rp) != nullptr, "%s", rp);

  struct timespec m1, m2, rt;
  clock_gettime(CLOCK_MONOTONIC, &m1);
  usleep(50000);
  clock_gettime(CLOCK_MONOTONIC, &m2);
  clock_gettime(CLOCK_REALTIME, &rt);
  long ms = (m2.tv_sec - m1.tv_sec) * 1000 + (m2.tv_nsec - m1.tv_nsec) / 1000000;
  RESULT("time.monotonic+usleep(50ms)", ms >= 45 && ms < 500, "elapsed=%ldms realtime=%lld", ms, (long long)rt.tv_sec);
  uint8_t rnd[16] = {};
  arc4random_buf(rnd, sizeof rnd);
  int uf = open("/dev/urandom", O_RDONLY);
  uint8_t ur[16] = {};
  ssize_t un = uf >= 0 ? read(uf, ur, sizeof ur) : -1;
  if (uf >= 0) close(uf);
  RESULT("entropy.arc4random+/dev/urandom", un == 16, "urandom_read=%zd", un);
}

// ---------------------------------------------------------------- sockets
static void test_sockets_basic() {
  out("-- sockets --");
  int sp[2];
  bool ok = socketpair(AF_UNIX, SOCK_STREAM, 0, sp) == 0;
  char c = 0;
  ok = ok && write(sp[0], "x", 1) == 1 && read(sp[1], &c, 1) == 1 && c == 'x';
  if (ok) { close(sp[0]); close(sp[1]); }
  RESULT("socket.socketpair(AF_UNIX)", ok, "");
  int s6 = socket(AF_INET6, SOCK_STREAM, 0);
  RESULT("socket(AF_INET6)", s6 >= 0, "errno=%d", s6 < 0 ? errno : 0);
  if (s6 >= 0) close(s6);
  int kq = kqueue();
  RESULT("kqueue()", kq >= 0, "errno=%d", kq < 0 ? errno : 0);
  if (kq >= 0) close(kq);
  int pf[2];
  RESULT("pipe2(O_CLOEXEC|O_NONBLOCK)", pipe2(pf, O_CLOEXEC | O_NONBLOCK) == 0, "");
}

// Serve the report with a kqueue-driven accept loop (Kestrel's socket engine on BSD is kqueue-based).
static void serve_report() {
  int ls = socket(AF_INET, SOCK_STREAM, 0);
  int one = 1;
  setsockopt(ls, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
  struct sockaddr_in a = {};
  a.sin_family = AF_INET;
  a.sin_port = htons(PROBE_PORT);
  a.sin_addr.s_addr = htonl(INADDR_ANY);
  if (bind(ls, (sockaddr*)&a, sizeof a) != 0 || listen(ls, 16) != 0) {
    klog_printf("[capprobe] bind/listen :%d failed errno=%d\n", PROBE_PORT, errno);
    return;
  }
  fcntl(ls, F_SETFL, O_NONBLOCK);
  int kq = kqueue();
  struct kevent ev;
  EV_SET(&ev, ls, EVFILT_READ, EV_ADD, 0, 0, nullptr);
  kevent(kq, &ev, 1, nullptr, 0, nullptr);
  klog_printf("[capprobe] serving report on :%d for %ds\n", PROBE_PORT, SERVE_SECONDS);
  time_t end = time(nullptr) + SERVE_SECONDS;
  int served = 0;
  while (time(nullptr) < end) {
    struct timespec to = {1, 0};
    struct kevent got;
    if (kevent(kq, nullptr, 0, &got, 1, &to) <= 0) continue;
    int c = accept(ls, nullptr, nullptr);
    if (c < 0) continue;
    char req[512];
    usleep(20000);
    recv(c, req, sizeof req, MSG_DONTWAIT);
    std::string body = g_report;
    char hdr[160];
    int hl = snprintf(hdr, sizeof hdr,
                      "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: %zu\r\nConnection: close\r\n\r\n",
                      body.size());
    send(c, hdr, hl, 0);
    send(c, body.data(), body.size(), 0);
    close(c);
    served++;
  }
  klog_printf("[capprobe] done, served %d requests\n", served);
  close(kq);
  close(ls);
}

static void save_report() {
  mkdir(OUT_DIR, 0777);
  int fd = open(OUT_FILE, O_CREAT | O_TRUNC | O_WRONLY, 0644);
  if (fd >= 0) { write(fd, g_report.data(), g_report.size()); close(fd); }
}

int main() {
  out("capprobe v2 (ps5-payload-sdk v0.45)");
  install_fault_handlers();
  test_identity();
  run_exec_suite("as launched");
  save_report();
  test_memory();
  save_report();
  test_threads();
  test_exceptions();
  test_files_time();
  test_sockets_basic();
  save_report();

  // Same JIT tests again with all capability bits set (what test_privileges sample does for ptrace).
  pid_t pid = getpid();
  uint8_t caps[16], allcaps[16];
  memset(allcaps, 0xff, sizeof allcaps);
  kernel_get_ucred_caps(pid, caps);
  if (kernel_set_ucred_caps(pid, allcaps) == 0) {
    run_exec_suite("caps=ff..ff");
    kernel_set_ucred_caps(pid, caps);
  } else {
    out("could not raise caps");
  }
  out("-- jailbreak escape hatch --");
  test_exec_kernel_mprotect();
  out("END");
  save_report();
  serve_report();
  return 0;
}
