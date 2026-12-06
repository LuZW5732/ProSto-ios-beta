#include "PS7zExtract.h"

#include "Archive/lzma/PS7zPrefix.h"
#include "Archive/lzma/7z.h"
#include "Archive/lzma/7zCrc.h"

#include <pthread.h>
#include <stdlib.h>
#include <string.h>

typedef struct {
    ILookInStream vt;
    const uint8_t *bytes;
    size_t size;
    size_t position;
} PS7zMemStream;

static SRes PS7zLook(ILookInStreamPtr stream, const void **buffer, size_t *size)
{
    const PS7zMemStream *memory = (const PS7zMemStream *)stream;
    size_t available = memory->size - memory->position;
    if (*size > available) *size = available;
    *buffer = memory->bytes + memory->position;
    return SZ_OK;
}

static SRes PS7zSkip(ILookInStreamPtr stream, size_t size)
{
    PS7zMemStream *memory = (PS7zMemStream *)stream;
    if (size > memory->size - memory->position) return SZ_ERROR_INPUT_EOF;
    memory->position += size;
    return SZ_OK;
}

static SRes PS7zRead(ILookInStreamPtr stream, void *buffer, size_t *size)
{
    const void *source;
    PS7zLook(stream, &source, size);
    if (*size) memcpy(buffer, source, *size);
    return PS7zSkip(stream, *size);
}

static SRes PS7zSeek(ILookInStreamPtr stream, Int64 *position, ESzSeek origin)
{
    PS7zMemStream *memory = (PS7zMemStream *)stream;
    Int64 base;
    switch (origin) {
        case SZ_SEEK_SET: base = 0; break;
        case SZ_SEEK_CUR: base = (Int64)memory->position; break;
        case SZ_SEEK_END: base = (Int64)memory->size; break;
        default: return SZ_ERROR_PARAM;
    }
    if (*position < -base || *position > (Int64)memory->size - base) return SZ_ERROR_INPUT_EOF;
    *position += base;
    memory->position = (size_t)*position;
    return SZ_OK;
}

/* The SDK allocates decoded headers and whole solid blocks before emitting any files. */
typedef struct {
    ISzAlloc vt;
    size_t available;
    int limitExceeded;
} PS7zAllocator;

typedef union {
    size_t size;
    long double alignment;
    void *pointerAlignment;
} PS7zAllocation;

static void *PS7zAlloc(ISzAllocPtr allocator, size_t size)
{
    PS7zAllocator *memory = (PS7zAllocator *)allocator;
    if (!size) return NULL;
    if (size > SIZE_MAX - sizeof(PS7zAllocation) ||
        size + sizeof(PS7zAllocation) > memory->available) {
        memory->limitExceeded = 1;
        return NULL;
    }
    PS7zAllocation *allocation = malloc(size + sizeof(*allocation));
    if (!allocation) return NULL;
    allocation->size = size + sizeof(*allocation);
    memory->available -= allocation->size;
    return allocation + 1;
}

static void PS7zFree(ISzAllocPtr allocator, void *address)
{
    if (!address) return;
    PS7zAllocator *memory = (PS7zAllocator *)allocator;
    PS7zAllocation *allocation = (PS7zAllocation *)address - 1;
    memory->available += allocation->size;
    free(allocation);
}

static PSArchiveStatus PS7zStatus(SRes result, const PS7zAllocator *memory)
{
    switch (result) {
        case SZ_OK: return PSArchiveStatusOK;
        case SZ_ERROR_PS_ENCRYPTED: return PSArchiveStatusEncrypted;
        case SZ_ERROR_UNSUPPORTED: return PSArchiveStatusUnsupported;
        case SZ_ERROR_MEM: return memory->limitExceeded ? PSArchiveStatusTooLarge : PSArchiveStatusIOError;
        default: return PSArchiveStatusInvalid;
    }
}

static PSArchiveStatus PS7zDecodePath(const CSzArEx *db, UInt32 index, char **path)
{
    size_t length = SzArEx_GetFileNameUtf16(db, index, NULL);
    if (!length || length > SIZE_MAX / 3) return PSArchiveStatusUnsafePath;
    UInt16 *utf16 = malloc(length * sizeof(*utf16));
    char *utf8 = malloc(length * 3);
    PSArchiveStatus status = PSArchiveStatusIOError;
    if (utf16 && utf8) {
        status = PSArchiveStatusUnsafePath;
        SzArEx_GetFileNameUtf16(db, index, utf16);
        if (utf16[length - 1] != 0) goto done;
        size_t used = 0;
        for (size_t i = 0; i + 1 < length; ++i) {
            uint32_t scalar = utf16[i];
            if (scalar == 0) goto done;
            if (scalar >= 0xD800 && scalar <= 0xDBFF) {
                if (++i >= length - 1 || utf16[i] < 0xDC00 || utf16[i] > 0xDFFF) goto done;
                scalar = 0x10000 + ((scalar - 0xD800) << 10) + (utf16[i] - 0xDC00);
            } else if (scalar >= 0xDC00 && scalar <= 0xDFFF) {
                goto done;
            }
            unsigned width = scalar < 0x80 ? 1 : scalar < 0x800 ? 2 : scalar < 0x10000 ? 3 : 4;
            static const unsigned prefix[] = {0, 0, 0xC0, 0xE0, 0xF0};
            for (unsigned j = width - 1; j > 0; --j) {
                utf8[used + j] = (char)(0x80 | (scalar & 0x3F));
                scalar >>= 6;
            }
            utf8[used] = (char)(prefix[width] | scalar);
            used += width;
        }
        utf8[used] = '\0';
        *path = utf8;
        utf8 = NULL;
        status = PSArchiveStatusOK;
    }
done:
    free(utf16);
    free(utf8);
    return status;
}

static PSArchiveStatus PS7zCheckLimits(const CSzArEx *db, size_t maxEntries, uint64_t maxTotalBytes)
{
    if (db->NumFiles > maxEntries) return PSArchiveStatusTooLarge;
    uint64_t remaining = maxTotalBytes;
    for (UInt32 i = 0; i < db->NumFiles; ++i) {
        if (SzArEx_IsDir(db, i)) continue;
        UInt64 size = SzArEx_GetFileSize(db, i);
        if (size > remaining) return PSArchiveStatusTooLarge;
        remaining -= size;
    }
    for (UInt32 i = 0; i < db->db.NumFolders; ++i) {
        if (SzAr_GetFolderUnpackSize(&db->db, i) > maxTotalBytes) return PSArchiveStatusTooLarge;
    }
    return PSArchiveStatusOK;
}

static void PS7zInitializeCRC(void)
{
    CrcGenerateTable();
}

PSArchiveStatus PS7zExtractBuffer(const uint8_t *archiveData, size_t archiveSize,
                                  size_t maxEntries, uint64_t maxTotalBytes,
                                  PS7zFileCallback callback, void *context)
{
    if (!archiveData || !archiveSize || archiveSize > INT64_MAX || !callback) return PSArchiveStatusInvalid;
    static pthread_once_t crcOnce = PTHREAD_ONCE_INIT;
    if (pthread_once(&crcOnce, PS7zInitializeCRC) != 0) return PSArchiveStatusIOError;

    PS7zMemStream stream = {{PS7zLook, PS7zSkip, PS7zRead, PS7zSeek}, archiveData, archiveSize, 0};
    const size_t metadataBudget = 32U * 1024U * 1024U;
    PS7zAllocator memory = {{PS7zAlloc, PS7zFree}, metadataBudget, 0};
    CSzArEx db;
    SzArEx_Init(&db);
    Byte *outBuffer = NULL;
    size_t outBufferSize = 0;
    UInt32 blockIndex = (UInt32)-1;
    PSArchiveStatus status = PS7zStatus(SzArEx_Open(&db, &stream.vt, &memory.vt, &memory.vt), &memory);
    if (status == PSArchiveStatusOK) status = PS7zCheckLimits(&db, maxEntries, maxTotalBytes);
    memory.available += maxTotalBytes > SIZE_MAX - metadataBudget
        ? SIZE_MAX - metadataBudget : (size_t)maxTotalBytes;
    for (UInt32 i = 0; status == PSArchiveStatusOK && i < db.NumFiles; ++i) {
        char *path = NULL;
        status = PS7zDecodePath(&db, i, &path);
        if (status != PSArchiveStatusOK) break;
        if (SzArEx_IsDir(&db, i)) {
            status = callback(path, 1, NULL, 0, context);
        } else {
            size_t offset = 0, size = 0;
            SRes result = SzArEx_Extract(&db, &stream.vt, i, &blockIndex, &outBuffer, &outBufferSize,
                                        &offset, &size, &memory.vt, &memory.vt);
            status = PS7zStatus(result, &memory);
            if (status == PSArchiveStatusOK) {
                if (offset > outBufferSize || size > outBufferSize - offset ||
                    size != SzArEx_GetFileSize(&db, i) || (size && !outBuffer)) {
                    status = PSArchiveStatusInvalid;
                } else {
                    status = callback(path, 0, size ? outBuffer + offset : NULL, size, context);
                }
            }
        }
        free(path);
    }
    PS7zFree(&memory.vt, outBuffer);
    SzArEx_Free(&db, &memory.vt);
    return status;
}
