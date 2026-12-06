#include "PSUnrarExtract.h"

#include <mutex>
#include <new>
#include <string>
#include <vector>

#include "Archive/unrar/rar.hpp"

namespace {

// The UnRAR DLL API uses a process-wide error handler. Protect it for the
// entire archive session, including cleanup, and reject callback reentry.
std::recursive_mutex unrarMutex;
bool unrarActive = false;

struct ExtractionSession {
    ExtractionSession() { unrarActive = true; }
    ~ExtractionSession() { unrarActive = false; }
};

struct ArchiveHandle {
    ps_unrar::HANDLE handle;

    ~ArchiveHandle() {
        if (handle != nullptr) {
            ps_unrar::RARCloseArchive(handle);
        }
    }

    int close() {
        ps_unrar::HANDLE openHandle = handle;
        handle = nullptr;
        return ps_unrar::RARCloseArchive(openHandle);
    }
};

struct StreamState {
    PSUnrarWriteChunkCallback writeChunk;
    void *context;
    int status;
    uint64_t remaining;
    bool streaming;
};

PSArchiveStatus archiveError(int error) {
    switch (error) {
        case ERAR_SUCCESS:
            return PSArchiveStatusOK;
        case ERAR_MISSING_PASSWORD:
        case ERAR_BAD_PASSWORD:
            return PSArchiveStatusEncrypted;
        case ERAR_UNKNOWN_FORMAT:
        case ERAR_EREFERENCE:
            return PSArchiveStatusUnsupported;
        case ERAR_NO_MEMORY:
        case ERAR_LARGE_DICT:
        case ERAR_USER_LIMIT:
            return PSArchiveStatusTooLarge;
        case ERAR_EOPEN:
        case ERAR_ECREATE:
        case ERAR_ECLOSE:
        case ERAR_EREAD:
        case ERAR_EWRITE:
            return PSArchiveStatusIOError;
        default:
            return PSArchiveStatusInvalid;
    }
}

int CALLBACK unrarCallback(ps_unrar::UINT message, ps_unrar::LPARAM userData,
                           ps_unrar::LPARAM data, ps_unrar::LPARAM size) {
    auto &state = *reinterpret_cast<StreamState *>(userData);
    if (state.status != PSArchiveStatusOK) {
        return -1;
    }
    switch (message) {
        case ps_unrar::UCM_CHANGEVOLUME:
        case ps_unrar::UCM_CHANGEVOLUMEW:
            state.status = PSArchiveStatusUnsupported;
            break;
        case ps_unrar::UCM_NEEDPASSWORD:
        case ps_unrar::UCM_NEEDPASSWORDW:
            state.status = PSArchiveStatusEncrypted;
            break;
        case ps_unrar::UCM_LARGEDICT:
            state.status = PSArchiveStatusTooLarge;
            break;
        case ps_unrar::UCM_PROCESSDATA:
            if (!state.streaming || size < 0 || static_cast<uint64_t>(size) > state.remaining) {
                state.status = PSArchiveStatusInvalid;
            } else if (size != 0) {
                try {
                    state.status = state.writeChunk(reinterpret_cast<const uint8_t *>(data),
                                                    static_cast<size_t>(size), state.context);
                    state.remaining -= static_cast<uint64_t>(size);
                } catch (...) {
                    state.status = PSArchiveStatusInvalid;
                }
            }
            break;
        default:
            state.status = PSArchiveStatusUnsupported;
            break;
    }
    return state.status == PSArchiveStatusOK ? 1 : -1;
}

bool encodePath(const std::wstring &wide, std::string &utf8) {
    if (wide.empty()) {
        return false;
    }
    for (size_t index = 0; index < wide.size(); ++index) {
        const uint32_t scalar = static_cast<uint32_t>(wide[index]);
        if (scalar >= 0xd800 && scalar <= 0xdbff) {
            if (++index == wide.size() || wide[index] < 0xdc00 || wide[index] > 0xdfff) {
                return false;
            }
        } else if ((scalar >= 0xdc00 && scalar <= 0xdfff) || scalar > 0x10ffff || scalar == 0) {
            return false;
        }
    }
    ps_unrar::WideToUtf(wide, utf8);
    return true;
}

int extractFile(const char *utf8ArchivePath, size_t maxEntries, uint64_t maxTotalBytes,
                PSUnrarBeginEntryCallback beginEntry, PSUnrarWriteChunkCallback writeChunk,
                PSUnrarEndEntryCallback endEntry, void *context) {
    std::string archivePathUTF8(utf8ArchivePath);
    std::wstring archivePath;
    std::string canonicalPath;
    if (!ps_unrar::UtfToWide(utf8ArchivePath, archivePath) || !encodePath(archivePath, canonicalPath) ||
        canonicalPath != archivePathUTF8) {
        return PSArchiveStatusInvalid;
    }

    StreamState state{writeChunk, context, PSArchiveStatusOK, 0, false};
    ps_unrar::RAROpenArchiveDataEx openData{};
    openData.ArcName = &archivePathUTF8[0];
    openData.ArcNameW = &archivePath[0];
    openData.OpenMode = RAR_OM_EXTRACT;
    openData.Callback = unrarCallback;
    openData.UserData = reinterpret_cast<ps_unrar::LPARAM>(&state);
    // Dictionary size is independent of output size. Allow ordinary dictionaries
    // for small archives and cap individual decoder allocations at 256 MiB.
    const uint64_t mib = 1024 * 1024;
    const uint64_t limitMiB = maxTotalBytes / mib + (maxTotalBytes % mib != 0);
    openData.MaxAllocate = static_cast<unsigned int>(limitMiB < 32 ? 32 : (limitMiB > 256 ? 256 : limitMiB));
    ArchiveHandle archive{ps_unrar::RAROpenArchiveEx(&openData)};
    if (state.status != PSArchiveStatusOK) {
        return state.status;
    }
    if (archive.handle == nullptr) {
        return openData.OpenResult == ERAR_SUCCESS ? PSArchiveStatusInvalid : archiveError(openData.OpenResult);
    }
    if (openData.Flags & ROADF_ENCHEADERS) {
        return PSArchiveStatusEncrypted;
    }
    if (openData.Flags & ROADF_VOLUME) {
        return PSArchiveStatusUnsupported;
    }
    ps_unrar::RARSetCallback(archive.handle, unrarCallback, openData.UserData);

    size_t entryCount = 0;
    uint64_t totalBytes = 0;
    // RARReadHeaderEx's fixed FileNameW field truncates long names.
    std::vector<wchar_t> wideName(MAXPATHSIZE + 1);
    for (;;) {
        ps_unrar::RARHeaderDataEx header{};
        header.FileNameEx = wideName.data();
        header.FileNameExSize = static_cast<unsigned int>(wideName.size());
        const int readResult = ps_unrar::RARReadHeaderEx(archive.handle, &header);
        if (state.status != PSArchiveStatusOK) {
            return state.status;
        }
        if (readResult == ERAR_END_ARCHIVE) {
            return archiveError(archive.close());
        }
        if (readResult != ERAR_SUCCESS) {
            return archiveError(readResult);
        }
        if (header.Flags & RHDF_ENCRYPTED) {
            return PSArchiveStatusEncrypted;
        }
        if (header.Flags & (RHDF_SPLITBEFORE | RHDF_SPLITAFTER)) {
            return PSArchiveStatusUnsupported;
        }
        if (header.RedirType != 0) {
            return PSArchiveStatusUnsafePath;
        }

        const bool isDir = (header.Flags & RHDF_DIRECTORY) != 0;
        const uint64_t entrySize = (static_cast<uint64_t>(header.UnpSizeHigh) << 32) | header.UnpSize;
        if (entryCount == maxEntries || entrySize > maxTotalBytes - totalBytes) {
            return PSArchiveStatusTooLarge;
        }
        if (isDir && entrySize != 0) {
            return PSArchiveStatusInvalid;
        }
        std::string path;
        if (!encodePath(wideName.data(), path) || path.size() >= MAXPATHSIZE) {
            return PSArchiveStatusUnsafePath;
        }
        int callbackStatus = beginEntry(path.c_str(), isDir, entrySize, context);
        if (callbackStatus != PSArchiveStatusOK) {
            return callbackStatus;
        }

        state.remaining = entrySize;
        state.streaming = !isDir;
        const int processResult = ps_unrar::RARProcessFileW(
            archive.handle, isDir ? RAR_SKIP : RAR_TEST, nullptr, nullptr);
        state.streaming = false;
        if (state.status != PSArchiveStatusOK) {
            return state.status;
        }
        if (processResult != ERAR_SUCCESS) {
            return archiveError(processResult);
        }
        if (state.remaining != 0) {
            return PSArchiveStatusInvalid;
        }
        callbackStatus = endEntry(context);
        if (callbackStatus != PSArchiveStatusOK) {
            return callbackStatus;
        }
        totalBytes += entrySize;
        ++entryCount;
    }
}

} // namespace

#if defined(__GNUC__)
extern "C" __attribute__((visibility("default")))
#else
extern "C"
#endif
int PSUnrarExtractFile(const char *utf8ArchivePath, size_t maxEntries,
                       uint64_t maxTotalBytes, PSUnrarBeginEntryCallback beginEntry,
                       PSUnrarWriteChunkCallback writeChunk,
                       PSUnrarEndEntryCallback endEntry, void *context) {
    if (utf8ArchivePath == nullptr || beginEntry == nullptr || writeChunk == nullptr || endEntry == nullptr) {
        return PSArchiveStatusInvalid;
    }
    try {
        const std::lock_guard<std::recursive_mutex> lock(unrarMutex);
        if (unrarActive) {
            return PSArchiveStatusInvalid;
        }
        const ExtractionSession session;
        return extractFile(utf8ArchivePath, maxEntries, maxTotalBytes, beginEntry, writeChunk, endEntry, context);
    } catch (const std::bad_alloc &) {
        return PSArchiveStatusTooLarge;
    } catch (...) {
        return PSArchiveStatusInvalid;
    }
}
