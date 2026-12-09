// ICU link test for the PS5: built by build.sh to prove the static libs link with the SDK toolchain.
// At run time it expects icudt77l.dat in the directory given as argv[1] (default /data/icu).
#include <stdio.h>
#include <unistd.h>

#include <unicode/ucal.h>
#include <unicode/ucol.h>
#include <unicode/uclean.h>
#include <unicode/udata.h>
#include <unicode/uloc.h>
#include <unicode/unum.h>
#include <unicode/ustring.h>
#include <unicode/utypes.h>
#include <unicode/uversion.h>

// The installed headers must describe the PS5 ABI (see configure_headers in build.sh).
static_assert(U_SIZEOF_WCHAR_T == sizeof(wchar_t), "ICU's U_SIZEOF_WCHAR_T does not match the compiler");
#ifndef U_WCHAR_IS_UTF16
#error "PS5 wchar_t is UTF-16; ICU headers should define U_WCHAR_IS_UTF16"
#endif
#if !U_DISABLE_RENAMING
#error "System.Globalization.Native's static shim needs unversioned ICU symbols (U_DISABLE_RENAMING)"
#endif

namespace {

const char *toUtf8(const UChar *s, int32_t len, char *buf, int32_t cap) {
    UErrorCode status = U_ZERO_ERROR;
    u_strToUTF8(buf, cap, nullptr, s, len, &status);
    return U_SUCCESS(status) ? buf : "<conversion failed>";
}

void report(const char *what, UErrorCode status) {
    printf("%-28s %s\n", what, u_errorName(status));
}

void collation() {
    UErrorCode status = U_ZERO_ERROR;
    UCollator *coll = ucol_open("de", &status);
    report("ucol_open(de)", status);
    if (U_FAILURE(status)) return;
    // German: "a-umlaut" sorts with "a", so it comes before "b".
    UCollationResult r = ucol_strcoll(coll, u"ä", -1, u"b", -1);
    printf("ucol_strcoll(ae, b)          %d (expect -1)\n", static_cast<int>(r));
    ucol_close(coll);
}

void numberFormat() {
    UErrorCode status = U_ZERO_ERROR;
    UNumberFormat *fmt = unum_open(UNUM_DECIMAL, nullptr, 0, "de-DE", nullptr, &status);
    report("unum_open(de-DE)", status);
    if (U_FAILURE(status)) return;
    UChar out[64];
    char utf8[128];
    int32_t len = unum_formatDouble(fmt, 1234567.891, out, 64, nullptr, &status);
    report("unum_formatDouble", status);
    if (U_SUCCESS(status)) printf("  1234567.891 -> %s (expect 1.234.567,891)\n", toUtf8(out, len, utf8, 128));
    unum_close(fmt);
}

void timeZone() {
    UErrorCode status = U_ZERO_ERROR;
    UChar tz[64];
    char utf8[128];
    int32_t len = ucal_getDefaultTimeZone(tz, 64, &status);
    report("ucal_getDefaultTimeZone", status);
    if (U_SUCCESS(status)) printf("  default zone: %s\n", toUtf8(tz, len, utf8, 128));
}

}  // namespace

int main(int argc, char **argv) {
    const char *dataDir = argc > 1 ? argv[1] : "/data/icu";
    u_setDataDirectory(dataDir);
    printf("ICU %s, data dir %s, default locale %s\n", U_ICU_VERSION, dataDir, uloc_getDefault());

    UErrorCode status = U_ZERO_ERROR;
    u_init(&status);
    report("u_init", status);

    collation();
    numberFormat();
    timeZone();

    fflush(stdout);
    _exit(0);
}
