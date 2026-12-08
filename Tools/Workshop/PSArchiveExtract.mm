#import "PSArchiveExtract.h"

#include "PS7zExtract.h"
#include "PSUnrarExtract.h"

#include <errno.h>
#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>

static const size_t PSArchiveMaxEntries = 8192;
static const uint64_t PSArchiveMaxTotalBytes = 1024ULL * 1024ULL * 1024ULL;
static const uint64_t PSArchiveMaxInputBytes = 1024ULL * 1024ULL * 1024ULL;

struct PSArchiveWriter {
    int rootFD;
    int fileFD;
};

static NSString *PSArchiveError(PSArchiveStatus status)
{
    switch (status) {
        case PSArchiveStatusOK: return nil;
        case PSArchiveStatusEncrypted: return @"该压缩包已加密，暂不支持直接安装。";
        case PSArchiveStatusTooLarge: return @"压缩包体积或文件数量超出安全限制。";
        case PSArchiveStatusUnsafePath: return @"压缩包包含不安全的路径，已拒绝解压。";
        case PSArchiveStatusIOError: return @"无法读取压缩包或写入解压目录。";
        case PSArchiveStatusUnsupported: return @"该压缩包使用了暂不支持的压缩方式或分卷格式。";
        default: return @"压缩包格式无效或文件已损坏。";
    }
}

static NSArray<NSString *> *PSArchivePathComponents(const char *utf8Path)
{
    NSString *path = [[NSString alloc] initWithUTF8String:utf8Path];
    path = [path stringByReplacingOccurrencesOfString:@"\\" withString:@"/"];
    while ([path hasPrefix:@"./"]) path = [path substringFromIndex:2];
    if (!path.length || [path hasPrefix:@"/"]) return nil;
    for (NSUInteger i = 0; i < path.length; ++i) {
        if ([path characterAtIndex:i] < 0x20) return nil;
    }

    NSMutableArray<NSString *> *components = [NSMutableArray array];
    for (NSString *part in [path componentsSeparatedByString:@"/"]) {
        if ([part isEqualToString:@".."]) return nil;
        if (part.length && ![part isEqualToString:@"."]) [components addObject:part];
    }
    NSString *first = components.firstObject;
    if (!first.length || (first.length >= 2 && [first characterAtIndex:1] == ':')) return nil;
    return components;
}

static PSArchiveStatus PSArchivePathError(int error)
{
    if (error == ELOOP || error == ENOTDIR || error == EEXIST || error == ENAMETOOLONG) {
        return PSArchiveStatusUnsafePath;
    }
    return PSArchiveStatusIOError;
}

static int PSArchiveBeginEntry(const char *utf8Path, int isDir, uint64_t, void *context)
{
    PSArchiveWriter *writer = static_cast<PSArchiveWriter *>(context);
    NSArray<NSString *> *components = PSArchivePathComponents(utf8Path);
    if (!components) return PSArchiveStatusUnsafePath;
    if (writer->fileFD >= 0) return PSArchiveStatusIOError;

    // Resolve each component relative to a verified directory descriptor. This
    // confines lookup to the destination and blocks symlinks at every level.
    int parent = writer->rootFD;
    PSArchiveStatus status = PSArchiveStatusOK;
    for (NSUInteger i = 0; i < components.count; ++i) {
        const char *name = components[i].fileSystemRepresentation;
        if (!name || !*name) {
            status = PSArchiveStatusUnsafePath;
            break;
        }
        if (!isDir && i + 1 == components.count) {
            writer->fileFD = openat(parent, name, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW | O_CLOEXEC, 0600);
            if (writer->fileFD < 0) status = PSArchivePathError(errno);
            break;
        }
        if (mkdirat(parent, name, 0700) != 0 && errno != EEXIST) {
            status = PSArchivePathError(errno);
            break;
        }
        int directory = openat(parent, name, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
        if (directory < 0) {
            status = PSArchivePathError(errno);
            break;
        }
        if (parent != writer->rootFD) close(parent);
        parent = directory;
    }
    if (parent != writer->rootFD) close(parent);
    return status;
}

static int PSArchiveWriteChunk(const uint8_t *data, size_t size, void *context)
{
    PSArchiveWriter *writer = static_cast<PSArchiveWriter *>(context);
    while (size) {
        ssize_t written = write(writer->fileFD, data, size);
        if (written < 0 && errno == EINTR) continue;
        if (written <= 0) return PSArchiveStatusIOError;
        data += written;
        size -= static_cast<size_t>(written);
    }
    return PSArchiveStatusOK;
}

static int PSArchiveEndEntry(void *context)
{
    PSArchiveWriter *writer = static_cast<PSArchiveWriter *>(context);
    if (writer->fileFD < 0) return PSArchiveStatusOK;
    int file = writer->fileFD;
    writer->fileFD = -1;
    return close(file) == 0 ? PSArchiveStatusOK : PSArchiveStatusIOError;
}

static PSArchiveStatus PSArchiveWrite7zEntry(const char *path, int isDir,
                                               const uint8_t *data, size_t size, void *context)
{
    int status = PSArchiveBeginEntry(path, isDir, size, context);
    if (status == PSArchiveStatusOK) status = PSArchiveWriteChunk(data, size, context);
    int closed = PSArchiveEndEntry(context);
    return static_cast<PSArchiveStatus>(status == PSArchiveStatusOK ? closed : status);
}

static PSArchiveStatus PSArchiveExtractToDirectory(NSURL *archiveURL, NSURL *destinationDir, BOOL rar)
{
    NSNumber *compressedSize = nil;
    if (!archiveURL.isFileURL || !destinationDir.isFileURL ||
        ![archiveURL getResourceValue:&compressedSize forKey:NSURLFileSizeKey error:NULL] ||
        !compressedSize) return PSArchiveStatusIOError;
    if (compressedSize.unsignedLongLongValue > PSArchiveMaxInputBytes) return PSArchiveStatusTooLarge;

    int root = open(destinationDir.fileSystemRepresentation, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
    if (root < 0) return PSArchivePathError(errno);
    PSArchiveWriter writer = {root, -1};
    PSArchiveStatus status;
    if (rar) {
        status = static_cast<PSArchiveStatus>(PSUnrarExtractFile(archiveURL.fileSystemRepresentation,
            PSArchiveMaxEntries, PSArchiveMaxTotalBytes, PSArchiveBeginEntry, PSArchiveWriteChunk,
            PSArchiveEndEntry, &writer));
    } else {
        NSData *archive = [NSData dataWithContentsOfURL:archiveURL options:NSDataReadingMappedIfSafe error:NULL];
        if (!archive) status = PSArchiveStatusIOError;
        else if (archive.length > PSArchiveMaxInputBytes) status = PSArchiveStatusTooLarge;
        else status = PS7zExtractBuffer(static_cast<const uint8_t *>(archive.bytes), archive.length,
            PSArchiveMaxEntries, PSArchiveMaxTotalBytes, PSArchiveWrite7zEntry, &writer);
    }
    PSArchiveEndEntry(&writer);
    close(root);
    return status;
}

BOOL PSExtract7zFileToDirectory(NSURL *archiveURL, NSURL *destinationDir, NSString **errorMessage)
{
    PSArchiveStatus status = PSArchiveExtractToDirectory(archiveURL, destinationDir, NO);
    if (errorMessage) *errorMessage = PSArchiveError(status);
    return status == PSArchiveStatusOK;
}

BOOL PSExtractRarFileToDirectory(NSURL *archiveURL, NSURL *destinationDir, NSString **errorMessage)
{
    PSArchiveStatus status = PSArchiveExtractToDirectory(archiveURL, destinationDir, YES);
    if (errorMessage) *errorMessage = PSArchiveError(status);
    return status == PSArchiveStatusOK;
}
