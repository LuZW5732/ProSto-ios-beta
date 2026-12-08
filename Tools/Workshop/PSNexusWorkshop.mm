#import "PSNexusWorkshop.h"
#import "PSArchiveExtract.h"
#import <Foundation/Foundation.h>
#import <UIKit/UIKit.h>
#import <WebKit/WebKit.h>
#import <Security/Security.h>
#include <stdio.h>
#include <zlib.h>

typedef void (^PSNexusInstallCompletion)(BOOL, NSString *, NSString *);
typedef void (^PSNexusJSONCompletion)(id);

static NSString *const PSNexusTranslationPreference = @"PSNexusWebTranslationEnabled";
static const NSUInteger PSNexusMaxArchive = 1024UL * 1024UL * 1024UL;
static const NSUInteger PSNexusMaxEntry = 128 * 1024 * 1024;
static const NSUInteger PSNexusMaxExpanded = 1024 * 1024 * 1024;

static NSString *PSNexusString(id value)
{
    return [value isKindOfClass:NSString.class] ? value : nil;
}

static NSDictionary *PSNexusDictionary(id value)
{
    return [value isKindOfClass:NSDictionary.class] ? value : nil;
}

static NSArray *PSNexusArray(id value)
{
    return [value isKindOfClass:NSArray.class] ? value : nil;
}

static BOOL PSNexusHTTPGood(NSURLResponse *response)
{
    if (![response isKindOfClass:NSHTTPURLResponse.class]) return NO;
    NSInteger status = ((NSHTTPURLResponse *)response).statusCode;
    return status >= 200 && status < 300;
}

static BOOL PSNexusIsWebHost(NSString *host)
{
    host = host.lowercaseString;
    return [host isEqualToString:@"nexusmods.com"] || [host hasSuffix:@".nexusmods.com"];
}

// Requests bearing credentials use a separate session and never follow redirects.
@interface PSNexusCredentialSessionDelegate : NSObject <NSURLSessionTaskDelegate>
@end

@implementation PSNexusCredentialSessionDelegate
- (void)URLSession:(NSURLSession *)session task:(NSURLSessionTask *)task
    willPerformHTTPRedirection:(NSHTTPURLResponse *)response newRequest:(NSURLRequest *)request
    completionHandler:(void (^)(NSURLRequest *))completionHandler
{
    completionHandler(nil);
}
@end

static NSURLSession *PSNexusCredentialSession(void)
{
    static NSURLSession *session;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        NSURLSessionConfiguration *config = NSURLSessionConfiguration.ephemeralSessionConfiguration;
        config.timeoutIntervalForRequest = 20;
        config.timeoutIntervalForResource = 40;
        config.HTTPCookieStorage = nil;
        config.URLCredentialStorage = nil;
        session = [NSURLSession sessionWithConfiguration:config delegate:[PSNexusCredentialSessionDelegate new]
                                          delegateQueue:nil];
    });
    return session;
}

static void PSNexusRequestJSON(NSURLRequest *request, PSNexusJSONCompletion completion)
{
    [[PSNexusCredentialSession() dataTaskWithRequest:request
        completionHandler:^(NSData *data, NSURLResponse *response, NSError *error) {
        id value = !error && PSNexusHTTPGood(response) && data.length
            ? [NSJSONSerialization JSONObjectWithData:data options:0 error:NULL] : nil;
        dispatch_async(dispatch_get_main_queue(), ^{ completion(value); });
    }] resume];
}

static void PSNexusAPI(NSString *path, NSString *key, PSNexusJSONCompletion completion)
{
    NSURL *url = [NSURL URLWithString:[@"https://api.nexusmods.com/v1/" stringByAppendingString:path]];
    NSMutableURLRequest *request = [NSMutableURLRequest requestWithURL:url];
    [request setValue:key forHTTPHeaderField:@"apikey"];
    [request setValue:@"application/json" forHTTPHeaderField:@"Accept"];
    PSNexusRequestJSON(request, completion);
}

static NSDictionary *PSNexusKeychainQuery(void)
{
    return @{ (__bridge id)kSecClass: (__bridge id)kSecClassGenericPassword,
              (__bridge id)kSecAttrService: @"com.probablystolen.ios.nexus",
              (__bridge id)kSecAttrAccount: @"nexus_api_session",
              (__bridge id)kSecAttrSynchronizable: @NO };
}

static NSDictionary *PSNexusLoadKeychain(void)
{
    NSMutableDictionary *query = [PSNexusKeychainQuery() mutableCopy];
    query[(__bridge id)kSecReturnData] = @YES;
    query[(__bridge id)kSecMatchLimit] = (__bridge id)kSecMatchLimitOne;
    CFTypeRef result = NULL;
    if (SecItemCopyMatching((__bridge CFDictionaryRef)query, &result) != errSecSuccess) return nil;
    NSData *data = CFBridgingRelease(result);
    return PSNexusDictionary([NSJSONSerialization JSONObjectWithData:data options:0 error:NULL]);
}

static BOOL PSNexusSaveKeychain(NSDictionary *state)
{
    NSData *data = [NSJSONSerialization dataWithJSONObject:state options:0 error:NULL];
    if (!data) return NO;
    NSDictionary *query = PSNexusKeychainQuery();
    NSDictionary *values = @{ (__bridge id)kSecValueData: data,
        (__bridge id)kSecAttrAccessible: (__bridge id)kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly };
    OSStatus status = SecItemUpdate((__bridge CFDictionaryRef)query, (__bridge CFDictionaryRef)values);
    if (status == errSecItemNotFound) {
        NSMutableDictionary *item = [query mutableCopy];
        [item addEntriesFromDictionary:values];
        status = SecItemAdd((__bridge CFDictionaryRef)item, NULL);
    }
    return status == errSecSuccess;
}

static uint16_t PSNexusLE16(const uint8_t *bytes)
{
    return bytes[0] | (uint16_t)bytes[1] << 8;
}

static uint32_t PSNexusLE32(const uint8_t *bytes)
{
    return PSNexusLE16(bytes) | (uint32_t)PSNexusLE16(bytes + 2) << 16;
}

static NSString *PSNexusArchivePath(const uint8_t *bytes, NSUInteger length, BOOL *directory)
{
    NSString *name = [[NSString alloc] initWithBytes:bytes length:length encoding:NSUTF8StringEncoding];
    if (!name) name = [[NSString alloc] initWithBytes:bytes length:length encoding:NSISOLatin1StringEncoding];
    if (!name.length || [name rangeOfCharacterFromSet:NSCharacterSet.controlCharacterSet].location != NSNotFound ||
        [name containsString:@"\\"] || [name containsString:@":"]) return nil;
    *directory = [name hasSuffix:@"/"];
    if (*directory) name = [name substringToIndex:name.length - 1];
    for (NSString *component in [name componentsSeparatedByString:@"/"]) {
        if (!component.length || [component isEqualToString:@"."] || [component isEqualToString:@".."]) return nil;
    }
    return name;
}

static NSData *PSNexusZipPayload(const uint8_t *bytes, NSUInteger packed, NSUInteger expanded, uint16_t method)
{
    if (method == 0) return packed == expanded ? [NSData dataWithBytes:bytes length:packed] : nil;
    if (method != Z_DEFLATED) return nil;
    NSMutableData *data = [NSMutableData dataWithLength:MAX(1, expanded)];
    z_stream stream = {};
    stream.next_in = (Bytef *)bytes;
    stream.avail_in = (uInt)packed;
    stream.next_out = (Bytef *)data.mutableBytes;
    stream.avail_out = (uInt)data.length;
    if (inflateInit2(&stream, -MAX_WBITS) != Z_OK) return nil;
    int status = inflate(&stream, Z_FINISH);
    BOOL complete = status == Z_STREAM_END && stream.total_out == expanded && stream.total_in == packed;
    inflateEnd(&stream);
    if (!complete) return nil;
    data.length = expanded;
    return data;
}

static BOOL PSNexusExtractZIP(NSData *archive, NSURL *staging)
{
    // The central directory supplies sizes for streaming ZIPs with data descriptors.
    NSUInteger length = archive.length;
    if (length < 22 || length > PSNexusMaxArchive) return NO;
    const uint8_t *bytes = (const uint8_t *)archive.bytes;
    NSUInteger end = length - 22;
    NSUInteger first = end > UINT16_MAX ? end - UINT16_MAX : 0;
    for (;;) {
        if (PSNexusLE32(bytes + end) == 0x06054b50 && PSNexusLE16(bytes + end + 20) == length - end - 22) break;
        if (end == first) return NO;
        --end;
    }
    NSUInteger count = PSNexusLE16(bytes + end + 10);
    NSUInteger centralSize = PSNexusLE32(bytes + end + 12);
    NSUInteger central = PSNexusLE32(bytes + end + 16);
    if (PSNexusLE16(bytes + end + 4) || PSNexusLE16(bytes + end + 6) ||
        PSNexusLE16(bytes + end + 8) != count || !count || count > 10000 ||
        central > end || centralSize != end - central) return NO;

    NSFileManager *manager = NSFileManager.defaultManager;
    NSMutableSet<NSString *> *paths = [NSMutableSet set];
    NSUInteger total = 0;
    NSUInteger cursor = central;
    for (NSUInteger i = 0; i < count; ++i) {
        @autoreleasepool {
            if (end - cursor < 46 || PSNexusLE32(bytes + cursor) != 0x02014b50) return NO;
            const uint8_t *entry = bytes + cursor;
            uint16_t flags = PSNexusLE16(entry + 8);
            uint16_t method = PSNexusLE16(entry + 10);
            NSUInteger packed = PSNexusLE32(entry + 20);
            NSUInteger expanded = PSNexusLE32(entry + 24);
            NSUInteger nameSize = PSNexusLE16(entry + 28);
            NSUInteger variableSize = nameSize + PSNexusLE16(entry + 30) + PSNexusLE16(entry + 32);
            NSUInteger local = PSNexusLE32(entry + 42);
            uint32_t fileType = (PSNexusLE32(entry + 38) >> 16) & 0170000;
            if (variableSize > end - cursor - 46 || PSNexusLE16(entry + 34) ||
                (flags & (1 | (1 << 6) | (1 << 13))) ||
                (fileType && fileType != 0040000 && fileType != 0100000) ||
                expanded > PSNexusMaxEntry || expanded > PSNexusMaxExpanded - total ||
                local > central || central - local < 30) return NO;
            cursor += 46 + variableSize;
            total += expanded;

            BOOL directory = NO;
            NSString *name = PSNexusArchivePath(entry + 46, nameSize, &directory);
            NSString *pathKey = name.precomposedStringWithCanonicalMapping.lowercaseString;
            if (!name || [paths containsObject:pathKey] ||
                (directory && expanded) || (fileType == 0040000 && !directory)) return NO;
            [paths addObject:pathKey];

            const uint8_t *header = bytes + local;
            NSUInteger payload = local + 30 + nameSize + PSNexusLE16(header + 28);
            if (PSNexusLE32(header) != 0x04034b50 || PSNexusLE16(header + 6) != flags ||
                PSNexusLE16(header + 8) != method || PSNexusLE16(header + 26) != nameSize ||
                payload > central || packed > central - payload) return NO;
            if (![[NSData dataWithBytes:header + 30 length:nameSize]
                   isEqualToData:[NSData dataWithBytes:entry + 46 length:nameSize]]) return NO;

            NSURL *destination = [staging URLByAppendingPathComponent:name isDirectory:directory];
            NSURL *parent = directory ? destination : destination.URLByDeletingLastPathComponent;
            if (![manager createDirectoryAtURL:parent withIntermediateDirectories:YES attributes:nil error:NULL]) return NO;
            if (directory) continue;
            NSData *data = PSNexusZipPayload(bytes + payload, packed, expanded, method);
            if (!data || crc32(0, (const Bytef *)data.bytes, (uInt)data.length) != PSNexusLE32(entry + 16) ||
                [manager fileExistsAtPath:destination.path] ||
                ![data writeToURL:destination options:NSDataWritingAtomic error:NULL]) return NO;
        }
    }
    return cursor == end;
}

@interface PSNexusManifestReader : NSObject <NSXMLParserDelegate>
@property(nonatomic, copy) NSString *modID;
@property(nonatomic, strong) NSMutableString *text;
@property(nonatomic) NSUInteger depth;
@property(nonatomic) NSUInteger idDepth;
@end

@implementation PSNexusManifestReader
- (void)parser:(NSXMLParser *)parser didStartElement:(NSString *)element namespaceURI:(NSString *)uri
  qualifiedName:(NSString *)qualifiedName attributes:(NSDictionary<NSString *, NSString *> *)attributes
{
    ++self.depth;
    if (!self.modID && !self.idDepth && [element caseInsensitiveCompare:@"ID"] == NSOrderedSame) {
        self.idDepth = self.depth;
        self.text = [NSMutableString string];
    }
}

- (void)parser:(NSXMLParser *)parser foundCharacters:(NSString *)string
{
    if (self.idDepth != self.depth || !self.idDepth) return;
    if (self.text.length + string.length > 256) {
        [parser abortParsing];
    } else {
        [self.text appendString:string];
    }
}

- (void)parser:(NSXMLParser *)parser foundCDATA:(NSData *)data
{
    NSString *text = [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding];
    if (text) [self parser:parser foundCharacters:text];
}

- (void)parser:(NSXMLParser *)parser didEndElement:(NSString *)element namespaceURI:(NSString *)uri
  qualifiedName:(NSString *)qualifiedName
{
    if (self.idDepth == self.depth) {
        self.modID = [self.text stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
        self.idDepth = 0;
    }
    --self.depth;
}

- (void)parser:(NSXMLParser *)parser foundInternalEntityDeclarationWithName:(NSString *)name value:(NSString *)value
{
    [parser abortParsing];
}
@end

static NSArray<NSURL *> *PSNexusChildren(NSURL *directory)
{
    return [NSFileManager.defaultManager contentsOfDirectoryAtURL:directory
        includingPropertiesForKeys:@[NSURLIsDirectoryKey, NSURLIsRegularFileKey]
        options:NSDirectoryEnumerationSkipsHiddenFiles error:NULL];
}

static NSURL *PSNexusManifestInDirectory(NSURL *directory)
{
    for (NSURL *child in PSNexusChildren(directory)) {
        if ([child.lastPathComponent caseInsensitiveCompare:@"manifest.xml"] != NSOrderedSame) continue;
        NSNumber *regular = nil;
        if ([child getResourceValue:&regular forKey:NSURLIsRegularFileKey error:NULL] && regular.boolValue) return child;
    }
    return nil;
}

static BOOL PSNexusCollectManifests(NSURL *directory, NSUInteger depth, NSMutableArray<NSURL *> *found)
{
    NSURL *direct = PSNexusManifestInDirectory(directory);
    if (direct) {
        [found addObject:direct];
        return found.count <= 1;
    }
    if (depth >= 4) return YES;
    for (NSURL *child in PSNexusChildren(directory)) {
        if ([child.lastPathComponent isEqualToString:@"__MACOSX"]) continue;
        NSNumber *directoryFlag = nil;
        if (![child getResourceValue:&directoryFlag forKey:NSURLIsDirectoryKey error:NULL] || !directoryFlag.boolValue) continue;
        if (!PSNexusCollectManifests(child, depth + 1, found)) return NO;
    }
    return YES;
}

static NSURL *PSNexusFindManifest(NSURL *staging)
{
    NSMutableArray<NSURL *> *found = [NSMutableArray array];
    if (!PSNexusCollectManifests(staging, 0, found)) return nil;
    return found.count == 1 ? found.firstObject : nil;
}

static NSString *PSNexusSafeModID(NSString *value)
{
    NSMutableString *safe = [NSMutableString string];
    for (NSUInteger i = 0; i < MIN(value.length, 128); ++i) {
        unichar c = [value characterAtIndex:i];
        BOOL allowed = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                       (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.';
        [safe appendFormat:@"%C", (unichar)(allowed ? c : '_')];
    }
    return [safe stringByTrimmingCharactersInSet:[NSCharacterSet characterSetWithCharactersInString:@"._-"]];
}

static NSString *PSNexusDownloadedExtension(NSURL *file, NSString *filename)
{
    uint8_t bytes[8];
    size_t length = 0;
    const char *path = file.fileSystemRepresentation;
    FILE *handle = path ? fopen(path, "rb") : NULL;
    if (handle) {
        length = fread(bytes, 1, sizeof(bytes), handle);
        fclose(handle);
    }
    if (length >= 4 && PSNexusLE32(bytes) == 0x04034b50) return @"zip";
    if (length >= 6 && PSNexusLE32(bytes) == 0xAFBC7A37 && PSNexusLE16(bytes + 4) == 0x1C27) return @"7z";
    if (length >= 6 && PSNexusLE32(bytes) == 0x21726152 && PSNexusLE16(bytes + 4) == 0x071A) return @"rar";
    return filename.pathExtension.lowercaseString;
}

static NSString *PSNexusInstallArchive(NSURL *archiveURL, NSURL *mods, NSString *filename,
                                       NSString *expected, NSString *nexusID, NSString **message)
{
    NSString *extension = PSNexusDownloadedExtension(archiveURL, filename ?: archiveURL.lastPathComponent);
    if (![@[@"zip", @"7z", @"rar"] containsObject:extension ?: @""]) {
        *message = @"无法识别模组压缩包格式，请选择 ZIP、7Z 或 RAR 文件。";
        return nil;
    }

    // A private staging directory on the destination volume keeps replacement transactional.
    NSFileManager *manager = NSFileManager.defaultManager;
    NSURL *staging = [mods URLByAppendingPathComponent:[@"." stringByAppendingString:NSUUID.UUID.UUIDString] isDirectory:YES];
    if (![manager createDirectoryAtURL:mods withIntermediateDirectories:YES attributes:nil error:NULL] ||
        ![manager createDirectoryAtURL:staging withIntermediateDirectories:NO attributes:nil error:NULL]) {
        *message = @"无法创建 Mods 目录中的安装暂存区。";
        return nil;
    }
    NSString *installed = nil;
    NSString *extractError = nil;
    BOOL extracted;
    if ([extension isEqualToString:@"zip"]) {
        NSNumber *size = nil;
        [archiveURL getResourceValue:&size forKey:NSURLFileSizeKey error:NULL];
        NSData *archive = size && size.unsignedLongLongValue <= PSNexusMaxArchive
            ? [NSData dataWithContentsOfURL:archiveURL options:NSDataReadingMappedIfSafe error:NULL] : nil;
        extracted = archive.length >= 4 && PSNexusLE32((const uint8_t *)archive.bytes) == 0x04034b50 &&
            PSNexusExtractZIP(archive, staging);
        if (!extracted) extractError = @"无法安全解压 ZIP，或压缩包已超过大小限制。";
    } else if ([extension isEqualToString:@"7z"]) {
        extracted = PSExtract7zFileToDirectory(archiveURL, staging, &extractError);
    } else {
        extracted = PSExtractRarFileToDirectory(archiveURL, staging, &extractError);
    }
    NSURL *manifest = extracted ? PSNexusFindManifest(staging) : nil;
    NSNumber *manifestSize = nil;
    [manifest getResourceValue:&manifestSize forKey:NSURLFileSizeKey error:NULL];
    if (!manifest || !manifestSize || manifestSize.unsignedLongLongValue > 1024 * 1024) {
        *message = extractError ?: @"找不到唯一可读取的 manifest.xml。";
    } else {
        NSXMLParser *parser = [[NSXMLParser alloc] initWithContentsOfURL:manifest];
        PSNexusManifestReader *reader = [PSNexusManifestReader new];
        parser.delegate = reader;
        parser.shouldResolveExternalEntities = NO;
        NSString *identifier = nil;
        if (![parser parse]) {
            *message = @"模组 manifest.xml 格式无效。";
        } else {
            identifier = PSNexusSafeModID(reader.modID);
            if (!identifier.length) identifier = PSNexusSafeModID(expected);
            if (!identifier.length && nexusID.length) identifier = [@"nexus_" stringByAppendingString:nexusID];
            if (!identifier.length) *message = @"模组 manifest.xml 缺少可用的模组 ID。";
        }
        if (identifier.length) {
            NSURL *source = manifest.URLByDeletingLastPathComponent;
            NSURL *destination = [mods URLByAppendingPathComponent:identifier isDirectory:YES];
            @synchronized (PSNexusManifestReader.class) {
                BOOL ok = [manager fileExistsAtPath:destination.path]
                    ? [manager replaceItemAtURL:destination withItemAtURL:source backupItemName:nil
                        options:NSFileManagerItemReplacementUsingNewMetadataOnly resultingItemURL:NULL error:NULL]
                    : [manager moveItemAtURL:source toURL:destination error:NULL];
                if (ok) installed = identifier;
                else *message = @"无法将模组安装到 Mods 目录。";
            }
        }
    }
    [manager removeItemAtURL:staging error:NULL];
    return installed;
}

NSString *PSNexusInstallLocalArchive(NSURL *archiveURL, NSURL *modsDirectory, NSString **errorMessage)
{
    NSString *message = nil;
    NSString *identifier = PSNexusInstallArchive(archiveURL, modsDirectory, nil, nil, nil, &message);
    if (errorMessage) *errorMessage = message;
    return identifier;
}

static void PSNexusFetchTranslationToken(void (^completion)(NSString *))
{
    // Called on the main queue, as are the network callbacks that update this cache.
    static NSString *token;
    static NSTimeInterval validUntil;
    if (token.length && NSProcessInfo.processInfo.systemUptime < validUntil) {
        completion(token);
        return;
    }
    NSURL *url = [NSURL URLWithString:@"https://edge.microsoft.com/translate/auth"];
    [[PSNexusCredentialSession() dataTaskWithURL:url completionHandler:^(NSData *data, NSURLResponse *response, NSError *error) {
        NSString *fresh = !error && PSNexusHTTPGood(response) && data.length <= 8192
            ? [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding] : nil;
        fresh = [fresh stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
        if ([fresh rangeOfCharacterFromSet:NSCharacterSet.whitespaceAndNewlineCharacterSet].location != NSNotFound) fresh = nil;
        dispatch_async(dispatch_get_main_queue(), ^{
            if (fresh.length) {
                token = fresh;
                validUntil = NSProcessInfo.processInfo.systemUptime + 8 * 60;
            }
            completion(fresh.length ? fresh : nil);
        });
    }] resume];
}

static void PSNexusTranslate(NSArray *texts, void (^completion)(NSArray *))
{
    NSMutableArray *items = [NSMutableArray arrayWithCapacity:texts.count];
    NSUInteger length = 0;
    for (id item in texts) {
        NSString *text = PSNexusString(item);
        if (!text.length || text.length > 800 || texts.count > 60 || (length += text.length) > 24000) {
            completion(nil);
            return;
        }
        [items addObject:@{@"Text": text}];
    }
    NSData *body = [NSJSONSerialization dataWithJSONObject:items options:0 error:NULL];
    if (!body) {
        completion(nil);
        return;
    }
    PSNexusFetchTranslationToken(^(NSString *token) {
        if (!token.length) {
            completion(nil);
            return;
        }
        NSURL *url = [NSURL URLWithString:
            @"https://api-edge.cognitive.microsofttranslator.com/translate?from=en&to=zh-Hans&api-version=3.0"];
        NSMutableURLRequest *request = [NSMutableURLRequest requestWithURL:url];
        request.HTTPMethod = @"POST";
        request.HTTPBody = body;
        [request setValue:@"application/json; charset=UTF-8" forHTTPHeaderField:@"Content-Type"];
        [request setValue:[@"Bearer " stringByAppendingString:token] forHTTPHeaderField:@"Authorization"];
        PSNexusRequestJSON(request, ^(id result) {
            NSArray *rows = PSNexusArray(result);
            NSMutableArray *translated = [NSMutableArray arrayWithCapacity:items.count];
            for (id row in rows) {
                id first = PSNexusArray(PSNexusDictionary(row)[@"translations"]).firstObject;
                NSString *text = PSNexusString(PSNexusDictionary(first)[@"text"]);
                if (!text.length) {
                    completion(nil);
                    return;
                }
                [translated addObject:text];
            }
            completion(translated.count == items.count ? translated : nil);
        });
    });
}

typedef void (^PSNexusFileCompletion)(NSURL *, NSString *);

API_AVAILABLE(ios(14.5))
@interface PSNexusWebDownload : NSObject <WKDownloadDelegate>
- (instancetype)initWithDownload:(WKDownload *)download progress:(UIProgressView *)progress
                      completion:(PSNexusFileCompletion)completion;
- (void)cancel;
@end

@implementation PSNexusWebDownload {
    WKDownload *_download;
    NSURL *_destination;
    NSString *_filename;
    NSTimer *_timer;
    PSNexusFileCompletion _completion;
}

- (instancetype)initWithDownload:(WKDownload *)download progress:(UIProgressView *)progress
                      completion:(PSNexusFileCompletion)completion
{
    self = [super init];
    if (self) {
        _download = download;
        _completion = [completion copy];
        download.delegate = self;
        NSProgress *downloadProgress = download.progress;
        _timer = [NSTimer scheduledTimerWithTimeInterval:0.2 repeats:YES block:^(NSTimer *timer) {
            [progress setProgress:downloadProgress.fractionCompleted animated:YES];
        }];
    }
    return self;
}

- (void)cancel
{
    [_timer invalidate];
    _completion = nil;
    NSURL *file = _destination;
    [_download cancel:^(NSData *resumeData) {
        if (file) [NSFileManager.defaultManager removeItemAtURL:file error:NULL];
    }];
}

- (void)download:(WKDownload *)download decideDestinationUsingResponse:(NSURLResponse *)response
    suggestedFilename:(NSString *)suggestedFilename completionHandler:(void (^)(NSURL *))completionHandler
    API_AVAILABLE(ios(14.5))
{
    _filename = [suggestedFilename copy];
    NSURL *temp = [NSURL fileURLWithPath:NSTemporaryDirectory() isDirectory:YES];
    _destination = [temp URLByAppendingPathComponent:NSUUID.UUID.UUIDString isDirectory:NO];
    completionHandler(_destination);
}

- (void)downloadDidFinish:(WKDownload *)download API_AVAILABLE(ios(14.5))
{
    [_timer invalidate];
    PSNexusFileCompletion completion = _completion;
    _completion = nil;
    if (completion) completion(_destination, _filename);
}

- (void)download:(WKDownload *)download didFailWithError:(NSError *)error
    resumeData:(NSData *)resumeData API_AVAILABLE(ios(14.5))
{
    [_timer invalidate];
    if (_destination) [NSFileManager.defaultManager removeItemAtURL:_destination error:NULL];
    PSNexusFileCompletion completion = _completion;
    _completion = nil;
    if (completion) completion(nil, nil);
}
@end

API_AVAILABLE(ios(13.0))
@interface PSNexusWebViewController : UIViewController <WKNavigationDelegate, WKUIDelegate>
- (instancetype)initWithModID:(NSString *)nexusID name:(NSString *)name expectedID:(NSString *)expected
                modsDirectory:(NSURL *)mods url:(NSURL *)url completion:(PSNexusInstallCompletion)completion;
- (void)translateCurrentPage;
- (void)restoreOriginalText;
@end

@implementation PSNexusWebViewController {
    NSString *_nexusID;
    NSString *_expectedID;
    NSURL *_modsDirectory;
    NSURL *_initialURL;
    PSNexusInstallCompletion _completion;
    WKWebView *_webView;
    UIView *_guideCard;
    UIStackView *_guide;
    UIButton *_guideToggle;
    UILabel *_guideText;
    UILabel *_translationStatus;
    UILabel *_downloadStatus;
    UIProgressView *_progress;
    UIBarButtonItem *_translateButton;
    id _activeDownload;
    NSUInteger _translationGeneration;
    BOOL _closed;
    BOOL _installing;
}

- (instancetype)initWithModID:(NSString *)nexusID name:(NSString *)name expectedID:(NSString *)expected
                modsDirectory:(NSURL *)mods url:(NSURL *)url completion:(PSNexusInstallCompletion)completion
{
    self = [super initWithNibName:nil bundle:nil];
    if (self) {
        _nexusID = [nexusID copy];
        _expectedID = [expected copy];
        _modsDirectory = mods;
        _initialURL = url;
        _completion = [completion copy];
        self.title = name.length ? name : (nexusID ? @"Nexus Mods" : @"Nexus Mods 登录");
    }
    return self;
}

- (UILabel *)guideLabelWithStyle:(UIFontTextStyle)style
{
    UILabel *label = [UILabel new];
    label.font = [UIFont preferredFontForTextStyle:style];
    label.adjustsFontForContentSizeCategory = YES;
    label.numberOfLines = 0;
    return label;
}

- (void)viewDidLoad
{
    [super viewDidLoad];
    self.view.backgroundColor = UIColor.systemBackgroundColor;
    self.navigationItem.leftBarButtonItem = [[UIBarButtonItem alloc] initWithTitle:@"关闭" style:UIBarButtonItemStylePlain
                                                                           target:self action:@selector(close)];
    _translateButton = [[UIBarButtonItem alloc] initWithTitle:@"" style:UIBarButtonItemStylePlain
                                                      target:self action:@selector(toggleTranslation)];
    [self updateTranslationButton];
    UIBarButtonItem *reload = [[UIBarButtonItem alloc] initWithTitle:@"刷新" style:UIBarButtonItemStylePlain
                                                             target:self action:@selector(reload)];
    self.navigationItem.rightBarButtonItems = @[reload, _translateButton];

    _guide = [UIStackView new];
    _guide.axis = UILayoutConstraintAxisVertical;
    _guide.spacing = 5;
    _guide.layoutMarginsRelativeArrangement = YES;
    _guide.layoutMargins = UIEdgeInsetsMake(6, 12, 10, 12);
    _guide.translatesAutoresizingMaskIntoConstraints = NO;
    _guideCard = [UIView new];
    _guideCard.backgroundColor = UIColor.secondarySystemBackgroundColor;
    _guideCard.layer.cornerRadius = 12;
    [_guideCard addSubview:_guide];
    [NSLayoutConstraint activateConstraints:@[
        [_guide.topAnchor constraintEqualToAnchor:_guideCard.topAnchor],
        [_guide.leadingAnchor constraintEqualToAnchor:_guideCard.leadingAnchor],
        [_guide.trailingAnchor constraintEqualToAnchor:_guideCard.trailingAnchor],
        [_guide.bottomAnchor constraintEqualToAnchor:_guideCard.bottomAnchor]
    ]];

    _guideToggle = [UIButton buttonWithType:UIButtonTypeSystem];
    _guideToggle.contentHorizontalAlignment = UIControlContentHorizontalAlignmentLeft;
    [_guideToggle setTitle:@"N 站中文下载引导：收起引导" forState:UIControlStateNormal];
    [_guideToggle addTarget:self action:@selector(toggleGuide) forControlEvents:UIControlEventTouchUpInside];
    _guideToggle.hidden = !_nexusID;
    [_guide addArrangedSubview:_guideToggle];
    _guideText = [self guideLabelWithStyle:UIFontTextStyleFootnote];
    _guideText.text = @"1. 未登录请先点右上角 Log in 登录 N 站（登录状态会自动保存）\n"
                      @"2. 在下方 Files 列表中找到主文件，点击 MANUAL DOWNLOAD\n"
                      @"3. 随后点击 SLOW DOWNLOAD 等待 5 秒，下载开始后启动器会自动接管并安装！";
    if (@available(iOS 14.5, *)) {
        _guideText.accessibilityHint = @"需要在网页上手动完成下载步骤。";
    } else {
        _guideText.text = [_guideText.text stringByAppendingString:@"\n自动接管需要 iOS 14.5 或更新版本。"];
    }
    _guideText.hidden = !_nexusID;
    [_guide addArrangedSubview:_guideText];

    _translationStatus = [self guideLabelWithStyle:UIFontTextStyleCaption1];
    _translationStatus.textColor = UIColor.secondaryLabelColor;
    _translationStatus.hidden = YES;
    [_guide addArrangedSubview:_translationStatus];
    _downloadStatus = [self guideLabelWithStyle:UIFontTextStyleFootnote];
    _downloadStatus.hidden = YES;
    [_guide addArrangedSubview:_downloadStatus];
    _progress = [[UIProgressView alloc] initWithProgressViewStyle:UIProgressViewStyleDefault];
    _progress.hidden = YES;
    [_guide addArrangedSubview:_progress];
    _guideCard.hidden = !_nexusID;

    WKWebViewConfiguration *configuration = [WKWebViewConfiguration new];
    configuration.websiteDataStore = WKWebsiteDataStore.defaultDataStore;
    _webView = [[WKWebView alloc] initWithFrame:CGRectZero configuration:configuration];
    _webView.translatesAutoresizingMaskIntoConstraints = NO;
    _webView.navigationDelegate = self;
    _webView.UIDelegate = self;
    UIStackView *layout = [[UIStackView alloc] initWithArrangedSubviews:@[_guideCard, _webView]];
    layout.axis = UILayoutConstraintAxisVertical;
    layout.translatesAutoresizingMaskIntoConstraints = NO;
    [self.view addSubview:layout];
    UILayoutGuide *safe = self.view.safeAreaLayoutGuide;
    [NSLayoutConstraint activateConstraints:@[
        [layout.topAnchor constraintEqualToAnchor:safe.topAnchor],
        [layout.leadingAnchor constraintEqualToAnchor:safe.leadingAnchor],
        [layout.trailingAnchor constraintEqualToAnchor:safe.trailingAnchor],
        [layout.bottomAnchor constraintEqualToAnchor:safe.bottomAnchor]
    ]];
    [_webView loadRequest:[NSURLRequest requestWithURL:_initialURL]];
}

- (void)toggleGuide
{
    _guideText.hidden = !_guideText.hidden;
    [_guideToggle setTitle:(_guideText.hidden ? @"N 站中文下载引导：展开引导" : @"N 站中文下载引导：收起引导")
                  forState:UIControlStateNormal];
}

- (void)reload
{
    [_webView reload];
}

- (void)close
{
    if (_installing) return;
    if (@available(iOS 14.5, *)) {
        [(PSNexusWebDownload *)_activeDownload cancel];
        _activeDownload = nil;
    }
    [self finishWithID:nil message:nil];
}

- (void)finishWithID:(NSString *)identifier message:(NSString *)message
{
    if (_closed) return;
    _closed = YES;
    ++_translationGeneration;
    [_webView stopLoading];
    PSNexusInstallCompletion completion = _completion;
    _completion = nil;
    [self dismissViewControllerAnimated:YES completion:^{
        if (completion) completion(identifier != nil, identifier, message);
    }];
}

- (void)updateTranslationButton
{
    BOOL enabled = PSNexusWorkshopClient.sharedClient.webTranslationEnabled;
    _translateButton.title = enabled ? @"原文" : @"译";
    _translateButton.accessibilityLabel = enabled ? @"恢复网页原文" : @"翻译网页为简体中文";
    _translateButton.accessibilityHint = @"启用后会将符合条件的可见网页文本发送给 Microsoft Translator。";
}

- (void)setTranslationUnavailable:(BOOL)unavailable
{
    _translationStatus.text = unavailable ? (_nexusID
        ? @"翻译服务暂不可用，可继续按上方引导点击 MANUAL / SLOW DOWNLOAD"
        : @"翻译服务暂不可用，可继续在网页上登录。") : nil;
    _translationStatus.hidden = !unavailable;
    _guideCard.hidden = !_nexusID && !unavailable;
}

- (void)toggleTranslation
{
    PSNexusWorkshopClient *client = PSNexusWorkshopClient.sharedClient;
    client.webTranslationEnabled = !client.webTranslationEnabled;
    [self updateTranslationButton];
    if (client.webTranslationEnabled) [self translateCurrentPage];
    else [self restoreOriginalText];
}

- (void)evaluateTranslationScript:(NSString *)script completion:(void (^)(id, NSError *))completion
{
    if (@available(iOS 14.0, *)) {
        WKContentWorld *world = [WKContentWorld worldWithName:@"PSNexusTranslation"];
        [_webView evaluateJavaScript:script inFrame:nil inContentWorld:world completionHandler:completion];
    } else {
        [_webView evaluateJavaScript:script completionHandler:completion];
    }
}

- (void)restoreOriginalText
{
    ++_translationGeneration;
    [self setTranslationUnavailable:NO];
    [self evaluateTranslationScript:
        @"(() => { const s = window.__psNexusTranslate; if (!s) return;"
         " for (const {node, translated} of s.entries) {"
         "   if (node.textContent === translated) node.textContent = node.__psOrigText;"
         "   delete node.__psOrigText;"
         " } delete window.__psNexusTranslate; })()" completion:nil];
}

- (BOOL)canTranslate
{
    NSURL *url = _webView.URL;
    return !_closed && PSNexusWorkshopClient.sharedClient.webTranslationEnabled &&
        [url.scheme.lowercaseString isEqualToString:@"https"] &&
        [url.host.lowercaseString isEqualToString:_initialURL.host.lowercaseString] &&
        [url.path isEqualToString:_initialURL.path];
}

- (void)translateCurrentPage
{
    if (![self canTranslate]) return;
    [self restoreOriginalText];
    [self translateBatch:0 generation:_translationGeneration];
}

- (void)translateBatch:(NSUInteger)batch generation:(NSUInteger)generation
{
    if (batch >= 10 || generation != _translationGeneration || ![self canTranslate]) return;
    NSString *collect = [NSString stringWithFormat:
        @"(() => {"
         " if (location.origin !== 'https://%@' || location.pathname.replace(/\\/$/, '') !== '%@') return [];"
         " if (!document.body || document.querySelector('#challenge-form, #cf-challenge-running, #challenge-stage')) return [];"
         " const generation = %lu; let s = window.__psNexusTranslate;"
         " if (!s || s.generation !== generation) {"
         "   s = {generation, entries: [], walker: document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT)};"
         "   window.__psNexusTranslate = s;"
         " }"
         " const texts = []; let size = 0;"
         " while (texts.length < 60 && size < 23200) {"
         "   const node = s.walker.nextNode(); if (!node) break;"
         "   const parent = node.parentElement, original = node.textContent, text = original.trim();"
         "   if (!parent || text.length > 800 || !/[a-z]{2}/i.test(text) ||"
         "       parent.closest('script,style,code,pre,input,textarea,form,[contenteditable],[hidden],[aria-hidden=true]') ||"
         "       /^(log in|files)$/i.test(text) || /\\b(manual|slow) download\\b/i.test(text)) continue;"
         "   const style = getComputedStyle(parent);"
         "   if (style.visibility !== 'visible' || !parent.getClientRects().length) continue;"
         "   node.__psOrigText = original;"
         "   s.entries.push({node, original, translated: null}); texts.push(text); size += text.length;"
         " } return texts; })()", _initialURL.host, _initialURL.path, (unsigned long)generation];
    __weak PSNexusWebViewController *weakSelf = self;
    [self evaluateTranslationScript:collect completion:^(id result, NSError *error) {
        PSNexusWebViewController *strongSelf = weakSelf;
        if (!strongSelf || generation != strongSelf->_translationGeneration || ![strongSelf canTranslate]) return;
        NSArray *texts = PSNexusArray(result);
        if (error || !texts) {
            [strongSelf setTranslationUnavailable:YES];
            return;
        }
        if (!texts.count) return;
        PSNexusTranslate(texts, ^(NSArray *translated) {
            PSNexusWebViewController *strongSelf = weakSelf;
            if (!strongSelf || generation != strongSelf->_translationGeneration || ![strongSelf canTranslate]) return;
            NSData *json = translated ? [NSJSONSerialization dataWithJSONObject:translated options:0 error:NULL] : nil;
            NSString *literal = json ? [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding] : nil;
            if (!literal) {
                [strongSelf setTranslationUnavailable:YES];
                return;
            }
            literal = [[literal stringByReplacingOccurrencesOfString:@"\u2028" withString:@"\\u2028"]
                                stringByReplacingOccurrencesOfString:@"\u2029" withString:@"\\u2029"];
            NSString *apply = [NSString stringWithFormat:
                @"(() => { const s = window.__psNexusTranslate; if (!s || s.generation !== %lu) return false;"
                 " const values = %@; const start = s.entries.length - values.length;"
                 " values.forEach((value, i) => { const entry = s.entries[start + i];"
                 "   if (entry.node.isConnected && entry.node.textContent === entry.original) {"
                 "     entry.translated = entry.original.replace(/^(\\s*)[\\s\\S]*?(\\s*)$/, (_, a, b) => a + value + b);"
                 "     entry.node.textContent = entry.translated;"
                 "   } }); return true; })()", (unsigned long)generation, literal];
            [strongSelf evaluateTranslationScript:apply completion:^(id applied, NSError *error) {
                PSNexusWebViewController *strongSelf = weakSelf;
                if (!strongSelf || generation != strongSelf->_translationGeneration) return;
                if (error || ![applied isEqual:@YES]) [strongSelf setTranslationUnavailable:YES];
                else [strongSelf translateBatch:batch + 1 generation:generation];
            }];
        });
    }];
}

- (void)webView:(WKWebView *)webView didCommitNavigation:(WKNavigation *)navigation
{
    ++_translationGeneration;
    [self setTranslationUnavailable:NO];
}

- (void)webView:(WKWebView *)webView didFinishNavigation:(WKNavigation *)navigation
{
    [self translateCurrentPage];
}

- (WKWebView *)webView:(WKWebView *)webView createWebViewWithConfiguration:(WKWebViewConfiguration *)configuration
    forNavigationAction:(WKNavigationAction *)action windowFeatures:(WKWindowFeatures *)windowFeatures
{
    NSString *scheme = action.request.URL.scheme.lowercaseString;
    if (!action.targetFrame && ([scheme isEqualToString:@"https"] || [scheme isEqualToString:@"http"])) {
        [webView loadRequest:action.request];
    }
    return nil;
}

- (void)webView:(WKWebView *)webView decidePolicyForNavigationAction:(WKNavigationAction *)action
    decisionHandler:(void (^)(WKNavigationActionPolicy))decisionHandler
{
    if (@available(iOS 14.5, *)) {
        if (_nexusID && !_activeDownload && !_installing && !_closed && action.shouldPerformDownload) {
            decisionHandler(WKNavigationActionPolicyDownload);
            return;
        }
    }
    decisionHandler(WKNavigationActionPolicyAllow);
}

- (void)webView:(WKWebView *)webView decidePolicyForNavigationResponse:(WKNavigationResponse *)navigationResponse
    decisionHandler:(void (^)(WKNavigationResponsePolicy))decisionHandler
{
    NSURLResponse *response = navigationResponse.response;
    NSHTTPURLResponse *http = [response isKindOfClass:NSHTTPURLResponse.class] ? (NSHTTPURLResponse *)response : nil;
    NSString *disposition = [http valueForHTTPHeaderField:@"Content-Disposition"];
    NSString *extension = response.URL.pathExtension.lowercaseString;
    if (@available(iOS 14.5, *)) {
        if (_nexusID && !_activeDownload && !_installing && !_closed && (!http || PSNexusHTTPGood(http)) &&
            (!navigationResponse.canShowMIMEType || [disposition.lowercaseString containsString:@"attachment"] ||
             [@[@"zip", @"7z", @"rar"] containsObject:extension ?: @""])) {
            decisionHandler(WKNavigationResponsePolicyDownload);
            return;
        }
    }
    decisionHandler(WKNavigationResponsePolicyAllow);
}

- (void)acceptDownload:(WKDownload *)download API_AVAILABLE(ios(14.5))
{
    if (_closed || _activeDownload || _installing) {
        [download cancel:^(NSData *resumeData) {}];
        return;
    }
    _progress.progress = 0;
    _progress.hidden = NO;
    _downloadStatus.hidden = NO;
    _downloadStatus.text = @"正在接管下载模组…";
    __weak PSNexusWebViewController *weakSelf = self;
    _activeDownload = [[PSNexusWebDownload alloc] initWithDownload:download progress:_progress
        completion:^(NSURL *file, NSString *filename) {
            PSNexusWebViewController *strongSelf = weakSelf;
            [strongSelf processDownload:file filename:filename];
        }];
}

- (void)webView:(WKWebView *)webView navigationResponse:(WKNavigationResponse *)response
    didBecomeDownload:(WKDownload *)download API_AVAILABLE(ios(14.5))
{
    [self acceptDownload:download];
}

- (void)webView:(WKWebView *)webView navigationAction:(WKNavigationAction *)action
    didBecomeDownload:(WKDownload *)download API_AVAILABLE(ios(14.5))
{
    [self acceptDownload:download];
}

- (void)processDownload:(NSURL *)file filename:(NSString *)filename
{
    _activeDownload = nil;
    _progress.hidden = YES;
    if (!file) {
        _downloadStatus.text = @"下载中断，请在网页中重试。";
        return;
    }
    _installing = YES;
    self.navigationItem.leftBarButtonItem.enabled = NO;
    _downloadStatus.text = @"正在检查并安装模组…";
    dispatch_async(dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{
        NSString *message = nil;
        NSString *identifier = PSNexusInstallArchive(file, self->_modsDirectory, filename,
                                                      self->_expectedID, self->_nexusID, &message);
        [NSFileManager.defaultManager removeItemAtURL:file error:NULL];
        dispatch_async(dispatch_get_main_queue(), ^{ [self finishWithID:identifier message:message]; });
    });
}
@end

static NSString *PSNexusNumericID(id value)
{
    NSString *text = PSNexusString(value);
    if (!text && [value isKindOfClass:NSNumber.class]) text = [value stringValue];
    if (!text.length || text.length > 19 || text.longLongValue <= 0 ||
        [text rangeOfCharacterFromSet:[[NSCharacterSet characterSetWithCharactersInString:@"0123456789"] invertedSet]].location
            != NSNotFound) return nil;
    return text;
}

static long long PSNexusTimestamp(id value)
{
    if (![value isKindOfClass:NSNumber.class] && ![value isKindOfClass:NSString.class]) return 0;
    return MAX(0LL, [value longLongValue]);
}

static BOOL PSNexusLooksLikeSourceArchive(NSDictionary *file)
{
    NSCharacterSet *separators = NSCharacterSet.alphanumericCharacterSet.invertedSet;
    for (NSString *key in @[@"name", @"file_name"]) {
        NSString *text = PSNexusString(file[key]).lowercaseString;
        if (!text.length) continue;
        if ([text containsString:@"source code"] || [text containsString:@"sourcecode"] ||
            [text containsString:@"源码"] || [text containsString:@"源代码"]) return YES;
        for (NSString *token in [text componentsSeparatedByCharactersInSet:separators]) {
            if ([token isEqualToString:@"source"] || [token isEqualToString:@"src"]) return YES;
        }
    }
    return NO;
}

static NSString *PSNexusMainArchiveFileID(id result)
{
    NSString *selected = nil;
    long long timestamp = 0;
    BOOL selectedIsSource = YES;
    for (id item in PSNexusArray(PSNexusDictionary(result)[@"files"])) {
        NSDictionary *file = PSNexusDictionary(item);
        NSString *fileID = PSNexusNumericID(file[@"file_id"]);
        NSString *extension = PSNexusString(file[@"file_name"]).pathExtension.lowercaseString;
        if (!fileID || ![PSNexusString(file[@"category_name"]).uppercaseString isEqualToString:@"MAIN"] ||
            ![@[@"zip", @"7z", @"rar"] containsObject:extension ?: @""]) continue;
        BOOL isSource = PSNexusLooksLikeSourceArchive(file);
        if (selected && !selectedIsSource && isSource) continue;
        long long uploaded = PSNexusTimestamp(file[@"uploaded_timestamp"]);
        if (!selected || (selectedIsSource && !isSource) || uploaded > timestamp ||
            (uploaded == timestamp && fileID.longLongValue > selected.longLongValue)) {
            selected = fileID;
            timestamp = uploaded;
            selectedIsSource = isSource;
        }
    }
    return selected;
}

static void PSNexusWhenPresenterReady(UIViewController *presenter, NSUInteger retries, void (^completion)(BOOL))
{
    UIViewController *presented = presenter.presentedViewController;
    if (!presented && presenter.viewIfLoaded.window && !presenter.isBeingDismissed) {
        completion(YES);
        return;
    }
    // The launcher opens Nexus from an action on a sheet that UIKit dismisses asynchronously.
    if (retries && (presented.isBeingDismissed || [presented isKindOfClass:UIAlertController.class])) {
        dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 100 * NSEC_PER_MSEC), dispatch_get_main_queue(), ^{
            PSNexusWhenPresenterReady(presenter, retries - 1, completion);
        });
        return;
    }
    completion(NO);
}

static void PSNexusPresentWeb(UIViewController *presenter, NSString *nexusID, NSString *name, NSString *expected,
                              NSURL *mods, PSNexusInstallCompletion completion) API_AVAILABLE(ios(13.0))
{
    NSURL *url = nexusID ? [NSURL URLWithString:[NSString stringWithFormat:
        @"https://www.nexusmods.com/probablystolen/mods/%@?tab=files", nexusID]]
        : [NSURL URLWithString:@"https://users.nexusmods.com/auth/sign_in"];
    PSNexusWebViewController *browser = [[PSNexusWebViewController alloc]
        initWithModID:nexusID name:name expectedID:expected modsDirectory:mods url:url completion:completion];
    UINavigationController *navigation = [[UINavigationController alloc] initWithRootViewController:browser];
    navigation.modalPresentationStyle = UIModalPresentationFullScreen;
    [presenter presentViewController:navigation animated:YES completion:nil];
}

API_AVAILABLE(ios(13.0))
@interface PSNexusPremiumDownload : NSObject
- (void)startFrom:(UIViewController *)presenter key:(NSString *)key modID:(NSString *)nexusID
       expectedID:(NSString *)expected modsDirectory:(NSURL *)mods
            result:(PSNexusInstallCompletion)result fallback:(void (^)(void))fallback;
@end

@implementation PSNexusPremiumDownload {
    UIAlertController *_alert;
    UIAlertAction *_cancelAction;
    NSURLSessionDownloadTask *_task;
    NSTimer *_timer;
    BOOL _finished;
    BOOL _installing;
}

- (void)finish:(void (^)(void))completion
{
    if (_finished) return;
    _finished = YES;
    [_timer invalidate];
    _timer = nil;
    _task = nil;
    [_alert dismissViewControllerAnimated:YES completion:completion];
    _alert = nil;
    _cancelAction = nil;
}

- (void)startFrom:(UIViewController *)presenter key:(NSString *)key modID:(NSString *)nexusID
       expectedID:(NSString *)expected modsDirectory:(NSURL *)mods
            result:(PSNexusInstallCompletion)result fallback:(void (^)(void))fallback
{
    _alert = [UIAlertController alertControllerWithTitle:@"正在通过 Nexus Premium 直下模组"
        message:@"正在查找主文件…" preferredStyle:UIAlertControllerStyleAlert];
    __weak PSNexusPremiumDownload *weakSelf = self;
    _cancelAction = [UIAlertAction actionWithTitle:@"取消" style:UIAlertActionStyleCancel handler:^(UIAlertAction *action) {
        PSNexusPremiumDownload *strongSelf = weakSelf;
        if (!strongSelf || strongSelf->_finished || strongSelf->_installing) return;
        strongSelf->_finished = YES;
        [strongSelf->_timer invalidate];
        [strongSelf->_task cancel];
        strongSelf->_task = nil;
        strongSelf->_alert = nil;
        strongSelf->_cancelAction = nil;
        if (result) result(NO, nil, nil);
    }];
    [_alert addAction:_cancelAction];
    NSString *path = [NSString stringWithFormat:@"games/probablystolen/mods/%@/", nexusID];
    [presenter presentViewController:_alert animated:YES completion:^{
        if (self->_finished) return;
        PSNexusAPI([path stringByAppendingString:@"files.json?category=main"], key, ^(id files) {
            if (self->_finished) return;
            NSString *fileID = PSNexusMainArchiveFileID(files);
            if (!fileID) {
                [self finish:fallback];
                return;
            }
            NSString *linkPath = [path stringByAppendingFormat:@"files/%@/download_link.json", fileID];
            PSNexusAPI(linkPath, key, ^(id response) {
                if (self->_finished) return;
                NSString *uri = PSNexusString(PSNexusDictionary(PSNexusArray(response).firstObject)[@"URI"]);
                NSURL *url = uri.length ? [NSURL URLWithString:uri] : nil;
                if (!url.host.length || ![url.scheme.lowercaseString isEqualToString:@"https"]) {
                    [self finish:fallback];
                    return;
                }
                [self downloadURL:url modID:nexusID expectedID:expected modsDirectory:mods result:result fallback:fallback];
            });
        });
    }];
}

- (void)downloadURL:(NSURL *)url modID:(NSString *)nexusID expectedID:(NSString *)expected
      modsDirectory:(NSURL *)mods result:(PSNexusInstallCompletion)result fallback:(void (^)(void))fallback
{
    NSURL *temporary = [[NSURL fileURLWithPath:NSTemporaryDirectory() isDirectory:YES]
        URLByAppendingPathComponent:NSUUID.UUID.UUIDString isDirectory:NO];
    _alert.message = @"正在下载…";
    _task = [NSURLSession.sharedSession downloadTaskWithURL:url
        completionHandler:^(NSURL *location, NSURLResponse *response, NSError *error) {
        // NSURLSession removes its temporary file when the callback returns.
        BOOL staged = !error && PSNexusHTTPGood(response) && location &&
            [NSFileManager.defaultManager moveItemAtURL:location toURL:temporary error:NULL];
        dispatch_async(dispatch_get_main_queue(), ^{
            if (self->_finished || !staged) {
                if (staged) [NSFileManager.defaultManager removeItemAtURL:temporary error:NULL];
                [self finish:fallback];
                return;
            }
            self->_installing = YES;
            self->_cancelAction.enabled = NO;
            [self->_timer invalidate];
            self->_alert.message = @"正在检查并安装模组…";
            dispatch_async(dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{
                NSString *message = nil;
                NSString *filename = response.suggestedFilename ?: url.lastPathComponent;
                NSString *identifier = PSNexusInstallArchive(temporary, mods, filename, expected, nexusID, &message);
                [NSFileManager.defaultManager removeItemAtURL:temporary error:NULL];
                dispatch_async(dispatch_get_main_queue(), ^{
                    [self finish:^{ if (result) result(identifier != nil, identifier, message); }];
                });
            });
        });
    }];
    __weak PSNexusPremiumDownload *weakSelf = self;
    _timer = [NSTimer scheduledTimerWithTimeInterval:0.25 repeats:YES block:^(NSTimer *timer) {
        PSNexusPremiumDownload *strongSelf = weakSelf;
        if (!strongSelf) {
            [timer invalidate];
            return;
        }
        int64_t received = strongSelf->_task.countOfBytesReceived;
        int64_t expected = strongSelf->_task.countOfBytesExpectedToReceive;
        if (expected > 0) {
            NSInteger percent = (NSInteger)MIN(100.0, (100.0 * received) / expected);
            strongSelf->_alert.message = [NSString stringWithFormat:@"正在下载… %ld%%", (long)percent];
        } else if (received > 0) {
            strongSelf->_alert.message = [NSString stringWithFormat:@"已下载 %@",
                [NSByteCountFormatter stringFromByteCount:received countStyle:NSByteCountFormatterCountStyleFile]];
        }
    }];
    [_task resume];
}
@end

@interface PSNexusWorkshopClient ()
@property(atomic, copy) NSDictionary *keychainState;
@property(nonatomic) NSUInteger validationGeneration;
@end

@implementation PSNexusWorkshopClient

+ (instancetype)sharedClient
{
    static PSNexusWorkshopClient *client;
    static dispatch_once_t once;
    dispatch_once(&once, ^{ client = [PSNexusWorkshopClient new]; });
    return client;
}

- (instancetype)init
{
    self = [super init];
    if (self) _keychainState = PSNexusLoadKeychain();
    return self;
}

- (BOOL)hasAPIKey
{
    return PSNexusString(self.keychainState[@"apiKey"]).length > 0;
}

- (BOOL)isPremium
{
    id premium = self.keychainState[@"isPremium"];
    return [premium isKindOfClass:NSNumber.class] && [premium boolValue];
}

- (NSString *)username
{
    return PSNexusString(self.keychainState[@"username"]);
}

- (BOOL)webTranslationEnabled
{
    return [NSUserDefaults.standardUserDefaults boolForKey:PSNexusTranslationPreference];
}

- (void)setWebTranslationEnabled:(BOOL)enabled
{
    [NSUserDefaults.standardUserDefaults setBool:enabled forKey:PSNexusTranslationPreference];
}

- (void)saveAndValidateAPIKey:(NSString *)apiKey
                  completion:(void (^)(BOOL, BOOL, NSString *, NSString *))completion
{
    NSString *key = [apiKey stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
    void (^validate)(void) = ^{
        NSUInteger generation = ++self.validationGeneration;
        if (!key.length || [key rangeOfCharacterFromSet:NSCharacterSet.controlCharacterSet].location != NSNotFound) {
            completion(NO, NO, nil, @"请输入有效的 Nexus API Key。");
            return;
        }
        PSNexusAPI(@"users/validate.json", key, ^(id result) {
            if (generation != self.validationGeneration) {
                completion(NO, NO, nil, @"API Key 验证已取消。");
                return;
            }
            NSDictionary *account = PSNexusDictionary(result);
            NSString *name = PSNexusString(account[@"name"]);
            id status = account[@"is_premium"];
            if (!name.length || ![status isKindOfClass:NSNumber.class]) {
                completion(NO, NO, nil, @"无法验证 Nexus API Key，请检查 Key 和网络连接。");
                return;
            }
            BOOL premium = [status boolValue];
            NSDictionary *state = @{@"apiKey": key, @"username": name, @"isPremium": @(premium)};
            if (!PSNexusSaveKeychain(state)) {
                completion(NO, NO, nil, @"无法将 Nexus API Key 保存到设备钥匙串。");
                return;
            }
            self.keychainState = state;
            completion(YES, premium, name, nil);
        });
    };
    if (NSThread.isMainThread) validate();
    else dispatch_async(dispatch_get_main_queue(), validate);
}

- (void)clearAPIKey
{
    void (^clear)(void) = ^{
        ++self.validationGeneration;
        SecItemDelete((__bridge CFDictionaryRef)PSNexusKeychainQuery());
        self.keychainState = nil;
    };
    if (NSThread.isMainThread) clear();
    else dispatch_sync(dispatch_get_main_queue(), clear);
}

- (void)clearWebCookiesWithCompletion:(void (^)(void))completion
{
    dispatch_async(dispatch_get_main_queue(), ^{
        WKWebsiteDataStore *store = WKWebsiteDataStore.defaultDataStore;
        NSSet<NSString *> *types = WKWebsiteDataStore.allWebsiteDataTypes;
        [store fetchDataRecordsOfTypes:types completionHandler:^(NSArray<WKWebsiteDataRecord *> *records) {
            NSMutableArray<WKWebsiteDataRecord *> *matches = [NSMutableArray array];
            for (WKWebsiteDataRecord *record in records) {
                if (PSNexusIsWebHost(record.displayName)) [matches addObject:record];
            }
            [store removeDataOfTypes:types forDataRecords:matches completionHandler:^{
                if (completion) dispatch_async(dispatch_get_main_queue(), completion);
            }];
        }];
    });
}

- (void)presentAccountLoginFrom:(UIViewController *)presenter completion:(void (^)(void))completion
{
    dispatch_async(dispatch_get_main_queue(), ^{
        PSNexusWhenPresenterReady(presenter, 10, ^(BOOL ready) {
            if (!ready) {
                if (completion) completion();
                return;
            }
            PSNexusPresentWeb(presenter, nil, nil, nil, nil, ^(BOOL installed, NSString *identifier, NSString *message) {
                if (completion) completion();
            });
        });
    });
}

- (void)downloadOrOpenMod:(NSString *)nexusModId modName:(NSString *)modName expectedModId:(NSString *)expectedModId
                     from:(UIViewController *)presenter toModsDirectory:(NSURL *)modsDirectory
               completion:(PSNexusInstallCompletion)completion
{
    dispatch_async(dispatch_get_main_queue(), ^{
        NSString *nexusID = PSNexusNumericID(nexusModId);
        if (!nexusID) {
            if (completion) completion(NO, nil, @"Nexus 模组编号无效。");
            return;
        }
        PSNexusWhenPresenterReady(presenter, 10, ^(BOOL ready) {
            if (!ready) {
                if (completion) completion(NO, nil, @"无法打开 Nexus Mods 下载窗口。");
                return;
            }
            void (^fallback)(void) = ^{
                PSNexusPresentWeb(presenter, nexusID, modName, expectedModId, modsDirectory, completion);
            };
            if (self.hasAPIKey && self.isPremium) {
                PSNexusPremiumDownload *operation = [PSNexusPremiumDownload new];
                [operation startFrom:presenter key:self.keychainState[@"apiKey"] modID:nexusID expectedID:expectedModId
                       modsDirectory:modsDirectory result:completion fallback:fallback];
            } else {
                fallback();
            }
        });
    });
}
@end
