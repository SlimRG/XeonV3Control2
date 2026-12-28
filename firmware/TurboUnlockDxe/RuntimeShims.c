/* Freestanding UEFI build: the C runtime is not linked, so the few memory
 * primitives the compiler may emit are provided here. Compiled with
 * -fno-builtin so the loops cannot turn back into calls to themselves. */

#include <stddef.h>

void *memset(void *dst, int value, size_t count)
{
    unsigned char *out = dst;
    while (count-- != 0) *out++ = (unsigned char)value;
    return dst;
}

void *memcpy(void *dst, const void *src, size_t count)
{
    unsigned char *out = dst;
    const unsigned char *in = src;
    while (count-- != 0) *out++ = *in++;
    return dst;
}

void *memmove(void *dst, const void *src, size_t count)
{
    unsigned char *out = dst;
    const unsigned char *in = src;
    if (out < in) {
        while (count-- != 0) *out++ = *in++;
    } else {
        out += count;
        in += count;
        while (count-- != 0) *--out = *--in;
    }
    return dst;
}
