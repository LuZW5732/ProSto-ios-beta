#ifndef PS_7Z_EXTRACT_H
#define PS_7Z_EXTRACT_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef enum {
    PSArchiveStatusOK = 0,
    PSArchiveStatusInvalid = 1,
    PSArchiveStatusEncrypted = 2,
    PSArchiveStatusTooLarge = 3,
    PSArchiveStatusUnsafePath = 4,
    PSArchiveStatusIOError = 5,
    PSArchiveStatusUnsupported = 6
} PSArchiveStatus;

/* The path and file data are borrowed for the duration of the callback. */
typedef PSArchiveStatus (*PS7zFileCallback)(const char *utf8Path, int isDir,
                                            const uint8_t *data, size_t size, void *context);
PSArchiveStatus PS7zExtractBuffer(const uint8_t *archiveData, size_t archiveSize,
                                  size_t maxEntries, uint64_t maxTotalBytes,
                                  PS7zFileCallback callback, void *context);

#ifdef __cplusplus
}
#endif
#endif
