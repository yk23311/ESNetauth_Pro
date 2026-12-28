#include <windows.h>
#include <wincrypt.h>
#include "platform_if/platform.h"

#include <stdlib.h>
#include <string.h>

/* DPAPI uses the current Windows user's key. No UI or plaintext fallback. */
char* na_pf_protect_text(const char* text)
{
    if (!text || strlen(text) > 65535) return NULL;
    if (!*text) return calloc(1, 1);
    DATA_BLOB input = {(DWORD)strlen(text), (BYTE*)text}, output = {0};
    if (!CryptProtectData(&input, NULL, NULL, NULL, NULL, CRYPTPROTECT_UI_FORBIDDEN, &output))
        return NULL;
    char* result = malloc((size_t)output.cbData * 2 + 1);
    if (result) {
        static const char digits[] = "0123456789abcdef";
        for (DWORD i = 0; i < output.cbData; ++i) {
            result[i * 2] = digits[output.pbData[i] >> 4];
            result[i * 2 + 1] = digits[output.pbData[i] & 15];
        }
        result[output.cbData * 2] = '\0';
    }
    LocalFree(output.pbData);
    return result;
}

bool na_pf_unprotect_text(const char* encoded, char* dst, size_t cap)
{
    if (!encoded || !dst || !cap) return false;
    const size_t len = strlen(encoded);
    if (!len) { dst[0] = '\0'; return true; }
    if (len % 2 || len > 256 * 1024 || strspn(encoded, "0123456789abcdefABCDEF") != len) return false;
    DATA_BLOB input = {(DWORD)(len / 2), malloc(len / 2)}, output = {0};
    if (!input.pbData) return false;
    const bool ok = CryptStringToBinaryA(encoded, (DWORD)len, CRYPT_STRING_HEXRAW,
                                        input.pbData, &input.cbData, NULL, NULL) &&
                    CryptUnprotectData(&input, NULL, NULL, NULL, NULL, CRYPTPROTECT_UI_FORBIDDEN, &output);
    free(input.pbData);
    if (!ok) return false;
    const bool valid = output.cbData < cap && !memchr(output.pbData, 0, output.cbData);
    if (valid) {
        memcpy(dst, output.pbData, output.cbData);
        dst[output.cbData] = '\0';
    }
    SecureZeroMemory(output.pbData, output.cbData);
    LocalFree(output.pbData);
    return valid;
}
