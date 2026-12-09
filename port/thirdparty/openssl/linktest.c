/* Link test for the PS5 static OpenSSL build: exercises libcrypto (digest, DRBG)
 * and libssl (TLS context). Built by build.sh; only linked, not run, at build time. */
#include <stdio.h>
#include <openssl/crypto.h>
#include <openssl/evp.h>
#include <openssl/rand.h>
#include <openssl/ssl.h>
#include <openssl/err.h>

static void print_hex(const char *label, const unsigned char *buf, size_t len)
{
    printf("%s", label);
    for (size_t i = 0; i < len; i++)
        printf("%02x", buf[i]);
    printf("\n");
}

int main(void)
{
    int rc = 0;
    unsigned char md[EVP_MAX_MD_SIZE];
    unsigned int mdlen = 0;
    unsigned char rnd[16];
    static const char msg[] = "abc";

    printf("%s\n", OpenSSL_version(OPENSSL_VERSION));

    /* Expected: ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad */
    if (EVP_Digest(msg, sizeof(msg) - 1, md, &mdlen, EVP_sha256(), NULL) == 1) {
        print_hex("sha256(abc) = ", md, mdlen);
    } else {
        printf("EVP_Digest failed\n");
        ERR_print_errors_fp(stdout);
        rc = 1;
    }

    if (RAND_bytes(rnd, sizeof(rnd)) == 1) {
        print_hex("RAND_bytes  = ", rnd, sizeof(rnd));
    } else {
        printf("RAND_bytes failed\n");
        ERR_print_errors_fp(stdout);
        rc = 1;
    }

    SSL_CTX *ctx = SSL_CTX_new(TLS_method());
    if (ctx != NULL) {
        printf("SSL_CTX_new(TLS_method()) ok\n");
        SSL_CTX_free(ctx);
    } else {
        printf("SSL_CTX_new failed\n");
        ERR_print_errors_fp(stdout);
        rc = 1;
    }

    printf("linktest %s\n", rc == 0 ? "PASS" : "FAIL");
    return rc;
}
