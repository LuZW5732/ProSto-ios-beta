#ifndef PS_ZSTD_DECODE_H
#define PS_ZSTD_DECODE_H

#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

/* Decode a self-contained Zstandard stream or Steam VSZa chunk into a
 * caller-provided buffer. Return 1 only when exactly expectedSize bytes
 * were decoded and all supplied checksums match. On failure the caller
 * must discard the output. Input and output must not overlap. */
int PSZstdDecode(const void *input, size_t inputSize, void *output, size_t expectedSize);

#ifdef __cplusplus
}
#endif

#endif
