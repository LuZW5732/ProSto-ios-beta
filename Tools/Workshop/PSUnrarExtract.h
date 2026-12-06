#ifndef PS_UNRAR_EXTRACT_H
#define PS_UNRAR_EXTRACT_H

#include "PS7zExtract.h"

#ifdef __cplusplus
extern "C" {
#endif

/* Callback arguments are borrowed for the duration of the callback. Callbacks
 * return PSArchiveStatus values. A nonzero status stops extraction and is
 * returned to the caller. endEntry runs after successful entry processing. */
typedef int (*PSUnrarBeginEntryCallback)(const char *utf8Path, int isDir,
                                         uint64_t size, void *context);
typedef int (*PSUnrarWriteChunkCallback)(const uint8_t *data, size_t size, void *context);
typedef int (*PSUnrarEndEntryCallback)(void *context);

int PSUnrarExtractFile(const char *utf8ArchivePath, size_t maxEntries,
                       uint64_t maxTotalBytes, PSUnrarBeginEntryCallback beginEntry,
                       PSUnrarWriteChunkCallback writeChunk,
                       PSUnrarEndEntryCallback endEntry, void *context);

#ifdef __cplusplus
}
#endif
#endif
