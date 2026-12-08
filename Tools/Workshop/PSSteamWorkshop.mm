#import "PSSteamWorkshop.h"
#import "PSZstdDecode.h"
#import <Security/Security.h>
#import <CommonCrypto/CommonCryptor.h>
#import <CommonCrypto/CommonDigest.h>
#import <CoreImage/CoreImage.h>
#import <compression.h>
#import <os/lock.h>
#import <zlib.h>
#include <atomic>
#include <cerrno>
#include <chrono>
#include <fcntl.h>
#include <unistd.h>

static NSString *const PSDisclaimerKey = @"PSSteamDisclaimerAcceptedV1";
static NSString *const PSDeviceName = @"ProbablyStolen iOS Launcher";
static NSString *const PSNetworkError = @"无法连接 Steam，请检查网络或 UU / Steam 加速器后重试。";
static const uint32_t PSAppID = 4348910;
static const uint32_t PSDepotID = 4348910;
static const NSUInteger PSMaxChunk = 16 * 1024 * 1024;
static const NSInteger PSMaxConcurrentChunks = 4;
static const NSUInteger PSMaxManifest = 32 * 1024 * 1024;
static const NSUInteger PSMaxArchive = 1024UL * 1024UL * 1024UL;

typedef void (^PSAuthCompletion)(BOOL, NSString *, NSString *);
typedef void (^PSGuardCompletion)(BOOL, NSString *);
typedef void (^PSProgress)(float, NSString *);
typedef NSDictionary<NSNumber *, NSArray *> PSFields;

static uint64_t PSReadLE(const uint8_t *bytes, unsigned count)
{
    uint64_t value = 0;
    for (unsigned i = 0; i < count; ++i)
        value |= (uint64_t)bytes[i] << (8 * i);
    return value;
}

static void PSWriteLE(NSMutableData *data, uint64_t value, unsigned count)
{
    uint8_t bytes[8];
    for (unsigned i = 0; i < count; ++i)
        bytes[i] = value >> (8 * i);
    [data appendBytes:bytes length:count];
}

static void PBAppendVarint(NSMutableData *data, uint64_t value)
{
    uint8_t bytes[10];
    unsigned count = 0;
    while (value >= 128) {
        bytes[count++] = (value & 127) | 128;
        value >>= 7;
    }
    bytes[count++] = value;
    [data appendBytes:bytes length:count];
}

static void PBWriteVarint(NSMutableData *data, uint32_t field, uint64_t value)
{
    PBAppendVarint(data, (uint64_t)field << 3);
    PBAppendVarint(data, value);
}

static void PBWriteFixed32(NSMutableData *data, uint32_t field, uint32_t value)
    __attribute__((unused));

static void PBWriteFixed32(NSMutableData *data, uint32_t field, uint32_t value)
{
    PBAppendVarint(data, ((uint64_t)field << 3) | 5);
    PSWriteLE(data, value, 4);
}

static void PBWriteFixed64(NSMutableData *data, uint32_t field, uint64_t value)
{
    PBAppendVarint(data, ((uint64_t)field << 3) | 1);
    PSWriteLE(data, value, 8);
}

static void PBWriteBytes(NSMutableData *data, uint32_t field, NSData *value)
{
    PBAppendVarint(data, ((uint64_t)field << 3) | 2);
    PBAppendVarint(data, value.length);
    [data appendData:value];
}

static void PBWriteString(NSMutableData *data, uint32_t field, NSString *value)
{
    PBWriteBytes(data, field, [value dataUsingEncoding:NSUTF8StringEncoding] ?: [NSData data]);
}

static bool PBReadVarint(const uint8_t *bytes, NSUInteger length, NSUInteger &offset, uint64_t &value)
{
    value = 0;
    for (unsigned shift = 0; shift < 64 && offset < length; shift += 7) {
        uint8_t byte = bytes[offset++];
        if (shift == 63 && byte > 1) return false;
        value |= (uint64_t)(byte & 127) << shift;
        if (!(byte & 128)) return true;
    }
    return false;
}

static PSFields *PBReadFields(NSData *data)
{
    if (!data) return nil;
    NSMutableDictionary<NSNumber *, NSMutableArray *> *fields = [NSMutableDictionary dictionary];
    const uint8_t *bytes = (const uint8_t *)data.bytes;
    NSUInteger length = data.length;
    NSUInteger offset = 0;
    NSUInteger count = 0;
    while (offset < length) {
        uint64_t tag, value;
        if (++count > 262144 || !PBReadVarint(bytes, length, offset, tag) ||
            (tag >> 3) == 0 || (tag >> 3) > 0x1fffffff) return nil;
        id decoded;
        switch (tag & 7) {
            case 0:
                if (!PBReadVarint(bytes, length, offset, value)) return nil;
                decoded = @(value);
                break;
            case 1:
            case 5: {
                unsigned width = (tag & 7) == 1 ? 8 : 4;
                if (width > length - offset) return nil;
                decoded = @(PSReadLE(bytes + offset, width));
                offset += width;
                break;
            }
            case 2:
                if (!PBReadVarint(bytes, length, offset, value) || value > length - offset) return nil;
                decoded = [NSData dataWithBytes:bytes + offset length:(NSUInteger)value];
                offset += (NSUInteger)value;
                break;
            default:
                return nil;
        }
        NSNumber *field = @(tag >> 3);
        if (!fields[field]) fields[field] = [NSMutableArray array];
        [fields[field] addObject:decoded];
    }
    return (PSFields *)fields;
}

static uint64_t PBNumber(PSFields *fields, unsigned field)
{
    id value = fields[@(field)].lastObject;
    return [value isKindOfClass:NSNumber.class] ? [value unsignedLongLongValue] : 0;
}

static NSData *PBData(PSFields *fields, unsigned field)
{
    id value = fields[@(field)].lastObject;
    return [value isKindOfClass:NSData.class] ? value : nil;
}

static NSString *PBString(PSFields *fields, unsigned field)
{
    NSData *data = PBData(fields, field);
    return data ? [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding] : nil;
}

static NSDictionary *PSDictionary(id value)
{
    return [value isKindOfClass:NSDictionary.class] ? value : nil;
}

static NSArray *PSArray(id value)
{
    return [value isKindOfClass:NSArray.class] ? value : nil;
}

static NSString *PSString(id value)
{
    return [value isKindOfClass:NSString.class] ? value : nil;
}

static NSDictionary *PSJSON(NSData *data)
{
    return data.length ? PSDictionary([NSJSONSerialization JSONObjectWithData:data options:0 error:NULL]) : nil;
}

static uint64_t PSDecimalID(id value)
{
    NSString *string = PSString(value);
    if (!string && [value isKindOfClass:NSNumber.class]) string = [value stringValue];
    if (!string.length || string.length > 20) return 0;
    uint64_t number = 0;
    for (NSUInteger i = 0; i < string.length; ++i) {
        unichar digit = [string characterAtIndex:i];
        if (digit < '0' || digit > '9' || number > (UINT64_MAX - (digit - '0')) / 10) return 0;
        number = number * 10 + (digit - '0');
    }
    return number;
}

static NSString *PSIDString(uint64_t value)
{
    return [NSString stringWithFormat:@"%llu", (unsigned long long)value];
}

static uint64_t PSSteamIDFromToken(NSString *token)
{
    NSArray *segments = [token componentsSeparatedByString:@"."];
    if (segments.count != 3) return 0;
    NSString *base64 = [segments[1] stringByReplacingOccurrencesOfString:@"-" withString:@"+"];
    base64 = [base64 stringByReplacingOccurrencesOfString:@"_" withString:@"/"];
    while (base64.length % 4) base64 = [base64 stringByAppendingString:@"="];
    return PSDecimalID(PSJSON([[NSData alloc] initWithBase64EncodedString:base64 options:0])[@"sub"]);
}

static NSDictionary *PSKeychainQuery(void)
{
    return @{(__bridge id)kSecClass: (__bridge id)kSecClassGenericPassword,
             (__bridge id)kSecAttrService: @"com.probablystolen.ios.steam",
             (__bridge id)kSecAttrAccount: @"steam_refresh_session"};
}

static NSDictionary *PSLoadSession(void)
{
    NSMutableDictionary *query = [PSKeychainQuery() mutableCopy];
    query[(__bridge id)kSecReturnData] = @YES;
    query[(__bridge id)kSecMatchLimit] = (__bridge id)kSecMatchLimitOne;
    CFTypeRef result = NULL;
    if (SecItemCopyMatching((__bridge CFDictionaryRef)query, &result) != errSecSuccess) return nil;
    return PSJSON(CFBridgingRelease(result));
}

static BOOL PSSaveSession(NSString *account, NSString *token, uint64_t steamID)
{
    NSData *json = [NSJSONSerialization dataWithJSONObject:@{
        @"accountName": account, @"refreshToken": token, @"steamID64": PSIDString(steamID)
    } options:0 error:NULL];
    if (!json) return NO;
    NSDictionary *query = PSKeychainQuery();
    NSDictionary *attributes = @{(__bridge id)kSecValueData: json,
        (__bridge id)kSecAttrAccessible: (__bridge id)kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly};
    NSMutableDictionary *item = [query mutableCopy];
    [item addEntriesFromDictionary:attributes];
    OSStatus result = SecItemAdd((__bridge CFDictionaryRef)item, NULL);
    if (result == errSecDuplicateItem)
        result = SecItemUpdate((__bridge CFDictionaryRef)query, (__bridge CFDictionaryRef)attributes);
    return result == errSecSuccess;
}

static unsigned PSHexDigit(unichar digit)
{
    if (digit >= '0' && digit <= '9') return digit - '0';
    if (digit >= 'a' && digit <= 'f') return digit - 'a' + 10;
    if (digit >= 'A' && digit <= 'F') return digit - 'A' + 10;
    return 16;
}

static void PSDERLength(NSMutableData *der, NSUInteger length)
{
    if (length < 128) {
        PSWriteLE(der, length, 1);
        return;
    }
    unsigned width = 0;
    for (NSUInteger rest = length; rest; rest >>= 8) ++width;
    PSWriteLE(der, 0x80 | width, 1);
    while (width) PSWriteLE(der, length >> (8 * --width), 1);
}

static BOOL PSAppendDERInteger(NSMutableData *der, NSString *hex)
{
    if (!hex.length || hex.length > 2048) return NO;
    if (hex.length % 2) hex = [@"0" stringByAppendingString:hex];
    NSMutableData *integer = [NSMutableData data];
    for (NSUInteger i = 0; i < hex.length; i += 2) {
        unsigned high = PSHexDigit([hex characterAtIndex:i]);
        unsigned low = PSHexDigit([hex characterAtIndex:i + 1]);
        if (high > 15 || low > 15) return NO;
        unsigned byte = (high << 4) | low;
        if (!integer.length && !byte) continue;
        if (!integer.length && byte >= 128) PSWriteLE(integer, 0, 1);
        PSWriteLE(integer, byte, 1);
    }
    if (!integer.length) return NO;
    PSWriteLE(der, 2, 1);
    PSDERLength(der, integer.length);
    [der appendData:integer];
    return YES;
}

API_AVAILABLE(ios(13.0))
static NSString *PSEncryptPassword(NSString *password, NSString *modulus, NSString *exponent)
{
    NSMutableData *integers = [NSMutableData data];
    if (!PSAppendDERInteger(integers, modulus) || !PSAppendDERInteger(integers, exponent)) return nil;
    NSMutableData *der = [NSMutableData data];
    PSWriteLE(der, 0x30, 1);
    PSDERLength(der, integers.length);
    [der appendData:integers];
    NSDictionary *attributes = @{(__bridge id)kSecAttrKeyType: (__bridge id)kSecAttrKeyTypeRSA,
                                 (__bridge id)kSecAttrKeyClass: (__bridge id)kSecAttrKeyClassPublic};
    SecKeyRef key = SecKeyCreateWithData((__bridge CFDataRef)der, (__bridge CFDictionaryRef)attributes, NULL);
    if (!key) return nil;
    NSData *plain = [password dataUsingEncoding:NSUTF8StringEncoding];
    CFDataRef encrypted = plain ? SecKeyCreateEncryptedData(key, kSecKeyAlgorithmRSAEncryptionPKCS1,
                                                           (__bridge CFDataRef)plain, NULL) : NULL;
    CFRelease(key);
    NSData *result = CFBridgingRelease(encrypted);
    return [result base64EncodedStringWithOptions:0];
}

static UIImage *PSRenderQR(NSString *url)
{
    CIFilter *filter = [CIFilter filterWithName:@"CIQRCodeGenerator"];
    [filter setValue:[url dataUsingEncoding:NSUTF8StringEncoding] forKey:@"inputMessage"];
    [filter setValue:@"M" forKey:@"inputCorrectionLevel"];
    CIImage *output = filter.outputImage;
    if (!output) return nil;
    CGRect extent = CGRectIntegral(output.extent);
    CGImageRef modules = [[CIContext context] createCGImage:output fromRect:extent];
    if (!modules) return nil;
    const CGFloat module = 6;
    const CGFloat margin = 4 * module;
    CGSize size = CGSizeMake(extent.size.width * module + 2 * margin, extent.size.height * module + 2 * margin);
    UIGraphicsBeginImageContextWithOptions(size, YES, 1);
    CGContextRef ctx = UIGraphicsGetCurrentContext();
    UIImage *image = nil;
    if (ctx) {
        CGContextSetInterpolationQuality(ctx, kCGInterpolationNone);
        [UIColor.whiteColor setFill];
        UIRectFill(CGRectMake(0, 0, size.width, size.height));
        [[UIImage imageWithCGImage:modules] drawInRect:CGRectMake(margin, margin, size.width - 2 * margin, size.height - 2 * margin)];
        image = UIGraphicsGetImageFromCurrentImageContext();
    }
    UIGraphicsEndImageContext();
    CGImageRelease(modules);
    return image;
}

static NSString *PSErrorResult(uint64_t result)
{
    switch (result) {
        case 5: case 18: return @"Steam 账号或密码错误。";
        case 15: return @"Steam 拒绝了此请求。";
        case 20: return @"Steam 服务暂时不可用，请稍后重试。";
        case 27: return @"Steam 请求已过期，请重新登录。";
        case 63: case 65: case 88: return @"Steam Guard 验证码错误或已过期，请重试。";
        case 84: return @"Steam 登录尝试次数过多，请稍后再试。";
        default: return [NSString stringWithFormat:@"Steam 请求失败（EResult %@）。", PSIDString(result)];
    }
}

static NSData *PSDeviceDetails(void)
{
    NSMutableData *device = [NSMutableData data];
    PBWriteString(device, 1, PSDeviceName);
    PBWriteVarint(device, 2, 1);
    PBWriteVarint(device, 3, 10);
    return device;
}

static NSURLRequest *PSAuthRequest(NSString *method, NSData *body, BOOL post)
{
    NSString *base = [NSString stringWithFormat:@"https://api.steampowered.com/IAuthenticationService/%@/v1/", method];
    NSCharacterSet *unreserved = [NSCharacterSet characterSetWithCharactersInString:
        @"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~"];
    NSString *encoded = [[body base64EncodedStringWithOptions:0] stringByAddingPercentEncodingWithAllowedCharacters:unreserved];
    NSString *form = [@"input_protobuf_encoded=" stringByAppendingString:encoded];
    NSURL *url = [NSURL URLWithString:post ? base : [NSString stringWithFormat:@"%@?%@", base, form]];
    NSMutableURLRequest *request = [NSMutableURLRequest requestWithURL:url];
    if (post) {
        request.HTTPMethod = @"POST";
        request.HTTPBody = [form dataUsingEncoding:NSUTF8StringEncoding];
        [request setValue:@"application/x-www-form-urlencoded" forHTTPHeaderField:@"Content-Type"];
    }
    return request;
}

static NSTimeInterval PSPollInterval(PSFields *fields, unsigned field)
{
    union { uint32_t bits; float seconds; } interval;
    interval.bits = (uint32_t)PBNumber(fields, field);
    return interval.seconds > 0 && interval.seconds <= 3.402823466e+38F
        ? MAX(2.0, MIN(10.0, interval.seconds)) : 3.0;
}

API_AVAILABLE(ios(13.0))
@interface PSSteamHTTPSDelegate : NSObject <NSURLSessionTaskDelegate>
@end
@implementation PSSteamHTTPSDelegate
- (void)URLSession:(NSURLSession *)session task:(NSURLSessionTask *)task
willPerformHTTPRedirection:(NSHTTPURLResponse *)response newRequest:(NSURLRequest *)request
 completionHandler:(void (^)(NSURLRequest *))completionHandler
{
    // Auth forms and CM credentials must never follow a redirect.
    if ([task isKindOfClass:NSURLSessionWebSocketTask.class]) {
        completionHandler(nil);
        return;
    }
    NSURL *original = task.originalRequest.URL;
    BOOL credentialHost = [original.host isEqualToString:@"api.steampowered.com"];
    BOOL sameHost = [request.URL.host.lowercaseString isEqualToString:original.host.lowercaseString];
    BOOL secureDownload = [original.scheme isEqualToString:@"https"] && [request.URL.scheme isEqualToString:@"https"];
    completionHandler(!credentialHost && sameHost && secureDownload ? request : nil);
}
@end

API_AVAILABLE(ios(13.0))
static NSURLSession *PSNetworkSession(NSInteger maximumConnectionsPerHost = 0)
{
    NSURLSessionConfiguration *config = NSURLSessionConfiguration.ephemeralSessionConfiguration;
    if (maximumConnectionsPerHost > 0) config.HTTPMaximumConnectionsPerHost = maximumConnectionsPerHost;
    config.timeoutIntervalForRequest = 25;
    config.timeoutIntervalForResource = 180;
    config.HTTPCookieStorage = nil;
    config.URLCredentialStorage = nil;
    config.URLCache = nil;
    return [NSURLSession sessionWithConfiguration:config delegate:[PSSteamHTTPSDelegate new] delegateQueue:nil];
}

@interface PSSteamAuthSession : NSObject
@property(nonatomic, strong) NSURLSession *network;
@property(nonatomic, copy) PSAuthCompletion completion;
@property(nonatomic, copy) PSGuardCompletion guardCompletion;
@property(nonatomic, copy) void (^challenge)(NSString *, UIImage *, NSString *);
@property(nonatomic, copy) NSString *account;
@property(nonatomic, strong) NSData *requestID;
@property(nonatomic) uint64_t clientID;
@property(nonatomic) NSUInteger transientFailures;
@property(nonatomic) BOOL waitingForForeground;
@property(nonatomic) uint64_t steamID;
@property(nonatomic) NSTimeInterval interval;
@property(nonatomic) PSSteamGuardType guardType;
@property(nonatomic) BOOL polling;
@end
@implementation PSSteamAuthSession
@end

API_AVAILABLE(ios(13.0))
static void PSAuthCall(PSSteamAuthSession *auth, NSString *method, NSData *body, BOOL post,
                       void (^reply)(PSFields *, NSString *))
{
    [[auth.network dataTaskWithRequest:PSAuthRequest(method, body, post)
                    completionHandler:^(NSData *data, NSURLResponse *response, NSError *error) {
        NSHTTPURLResponse *http = (NSHTTPURLResponse *)response;
        NSString *errorText = nil;
        PSFields *fields = nil;
        if (error) errorText = PSNetworkError;
        else {
            NSString *result = [http valueForHTTPHeaderField:@"x-eresult"];
            if (result.length && PSDecimalID(result) != 1) errorText = PSErrorResult(PSDecimalID(result));
            else if (http.statusCode < 200 || http.statusCode >= 300)
                errorText = [NSString stringWithFormat:@"Steam 登录请求失败（HTTP %ld）。", (long)http.statusCode];
            else {
                if (data.length <= 512 * 1024) fields = PBReadFields(data ?: [NSData data]);
                if (!fields) errorText = @"Steam 返回了无效的登录数据。";
            }
        }
        dispatch_async(dispatch_get_main_queue(), ^{ reply(fields, errorText); });
    }] resume];
}


static NSData *PSInflate(NSData *input, NSUInteger size, int windowBits, NSUInteger limit)
{
    if (size > limit || input.length > UINT32_MAX) return nil;
    NSMutableData *output = [NSMutableData dataWithLength:size + 1];
    z_stream stream = {};
    stream.next_in = (Bytef *)input.bytes;
    stream.avail_in = (uInt)input.length;
    stream.next_out = (Bytef *)output.mutableBytes;
    stream.avail_out = (uInt)output.length;
    if (inflateInit2(&stream, windowBits) != Z_OK) return nil;
    int result = inflate(&stream, Z_FINISH);
    inflateEnd(&stream);
    if (result != Z_STREAM_END || stream.total_out != size || stream.avail_in != 0) return nil;
    output.length = size;
    return output;
}

static NSData *PSSteamSymmetricDecrypt(NSData *encrypted, NSData *key)
{
    if (key.length != 32 || encrypted.length < 32 || encrypted.length % 16) return nil;
    const uint8_t *bytes = (const uint8_t *)encrypted.bytes;
    uint8_t iv[16];
    size_t written = 0;
    if (CCCrypt(kCCDecrypt, kCCAlgorithmAES, kCCOptionECBMode, key.bytes, key.length, NULL,
                bytes, sizeof(iv), iv, sizeof(iv), &written) != kCCSuccess || written != sizeof(iv)) return nil;
    NSMutableData *output = [NSMutableData dataWithLength:encrypted.length];
    if (CCCrypt(kCCDecrypt, kCCAlgorithmAES, kCCOptionPKCS7Padding, key.bytes, key.length, iv,
                bytes + sizeof(iv), encrypted.length - sizeof(iv),
                output.mutableBytes, output.length, &written) != kCCSuccess) return nil;
    output.length = written;
    return output;
}

static NSString *PSShaHex(NSData *sha)
{
    const uint8_t *bytes = (const uint8_t *)sha.bytes;
    const char *digits = "0123456789abcdef";
    char value[CC_SHA1_DIGEST_LENGTH * 2 + 1] = {};
    for (unsigned i = 0; i < CC_SHA1_DIGEST_LENGTH; ++i) {
        value[i * 2] = digits[bytes[i] >> 4];
        value[i * 2 + 1] = digits[bytes[i] & 15];
    }
    return [NSString stringWithUTF8String:value];
}

// Steam VZip stores raw LZMA1. Apple Compression supports XZ/LZMA2.
// The range decoder uses the exact output size declared in the Steam footer.
struct PSLzmaRange {
    const uint8_t *input;
    NSUInteger size;
    NSUInteger position;
    uint32_t range;
    uint32_t code;
    bool valid;

    void Normalize()
    {
        if (range >= (1u << 24)) return;
        if (position == size) {
            valid = false;
            return;
        }
        range <<= 8;
        code = (code << 8) | input[position++];
    }

    unsigned Bit(uint16_t &probability)
    {
        Normalize();
        uint32_t bound = (range >> 11) * probability;
        if (code < bound) {
            range = bound;
            probability += (2048 - probability) >> 5;
            return 0;
        }
        range -= bound;
        code -= bound;
        probability -= probability >> 5;
        return 1;
    }

    unsigned Tree(uint16_t *probabilities, unsigned bits)
    {
        unsigned symbol = 1;
        for (unsigned i = 0; i < bits; ++i)
            symbol = (symbol << 1) | Bit(probabilities[symbol]);
        return symbol - (1u << bits);
    }

    unsigned ReverseTree(uint16_t *probabilities, unsigned bits)
    {
        unsigned symbol = 1, value = 0;
        for (unsigned i = 0; i < bits; ++i) {
            unsigned bit = Bit(probabilities[symbol]);
            symbol = (symbol << 1) | bit;
            value |= bit << i;
        }
        return value;
    }

    uint32_t Direct(unsigned bits)
    {
        uint32_t value = 0;
        for (unsigned i = 0; i < bits; ++i) {
            Normalize();
            range >>= 1;
            unsigned bit = code >= range;
            if (bit) code -= range;
            value = (value << 1) | bit;
        }
        return value;
    }
};

struct PSLzmaLength {
    uint16_t choice[2], low[16][8], mid[16][8], high[256];

    unsigned Read(PSLzmaRange &range, unsigned position)
    {
        if (!range.Bit(choice[0])) return range.Tree(low[position], 3);
        if (!range.Bit(choice[1])) return 8 + range.Tree(mid[position], 3);
        return 16 + range.Tree(high, 8);
    }
};

struct PSLzmaModels {
    uint16_t match[12][16], repeated[12], rep0[12], rep1[12], rep2[12], shortRep[12][16];
    uint16_t slot[4][64], distance[10][32], alignment[16];
    PSLzmaLength normalLength, repeatLength;
    uint16_t literal[16][768];
};

static bool PSLzmaDecode(const uint8_t *properties, const uint8_t *input, NSUInteger inputSize,
                         uint8_t *output, NSUInteger outputSize)
{
    if (inputSize < 5 || input[0] != 0 || properties[0] >= 225) return false;
    unsigned lc = properties[0] % 9, lp = properties[0] / 9 % 5, pb = properties[0] / 45;
    if (lc + lp > 4) return false;
    uint32_t dictionary = (uint32_t)PSReadLE(properties + 1, 4);
    if (dictionary < 4096) dictionary = 4096;
    PSLzmaRange range = {input, inputSize, 5, UINT32_MAX,
        (uint32_t)input[1] << 24 | (uint32_t)input[2] << 16 | (uint32_t)input[3] << 8 | input[4], true};
    PSLzmaModels models;
    // Every model starts at a 50% probability. Initialize its representation without array aliasing.
    const uint16_t initialProbability = 1024;
    for (NSUInteger i = 0; i < sizeof(models); i += sizeof(initialProbability))
        __builtin_memcpy((uint8_t *)&models + i, &initialProbability, sizeof(initialProbability));
    unsigned state = 0;
    uint32_t rep[4] = {};
    NSUInteger pos = 0;
    while (pos < outputSize && range.valid) {
        unsigned posState = pos & ((1u << pb) - 1);
        if (!range.Bit(models.match[state][posState])) {
            unsigned previous = pos ? output[pos - 1] : 0;
            unsigned context = ((pos & ((1u << lp) - 1)) << lc) | (previous >> (8 - lc));
            uint16_t *probabilities = models.literal[context];
            unsigned symbol = 1;
            if (state >= 7) {
                if (rep[0] >= pos) return false;
                unsigned matchByte = output[pos - rep[0] - 1];
                do {
                    unsigned matchBit = (matchByte >> 7) & 1;
                    matchByte <<= 1;
                    unsigned bit = range.Bit(probabilities[((1 + matchBit) << 8) + symbol]);
                    symbol = (symbol << 1) | bit;
                    if (bit != matchBit) break;
                } while (symbol < 256);
            }
            while (symbol < 256) symbol = (symbol << 1) | range.Bit(probabilities[symbol]);
            output[pos++] = (uint8_t)symbol;
            state = state < 4 ? 0 : (state < 10 ? state - 3 : state - 6);
            continue;
        }

        unsigned length = 1;
        if (range.Bit(models.repeated[state])) {
            bool shortMatch = false;
            if (range.Bit(models.rep0[state])) {
                unsigned index = !range.Bit(models.rep1[state]) ? 1 : (range.Bit(models.rep2[state]) ? 3 : 2);
                uint32_t distance = rep[index];
                for (; index > 0; --index) rep[index] = rep[index - 1];
                rep[0] = distance;
            } else {
                shortMatch = !range.Bit(models.shortRep[state][posState]);
            }
            if (!shortMatch) length = models.repeatLength.Read(range, posState) + 2;
            state = state < 7 ? (shortMatch ? 9 : 8) : 11;
        } else {
            rep[3] = rep[2]; rep[2] = rep[1]; rep[1] = rep[0];
            length = models.normalLength.Read(range, posState) + 2;
            state = state < 7 ? 7 : 10;
            unsigned slot = range.Tree(models.slot[MIN(length - 2, 3u)], 6);
            rep[0] = slot;
            if (slot >= 4) {
                unsigned bits = (slot >> 1) - 1;
                uint32_t distance = (2 | (slot & 1)) << bits;
                if (slot < 14) distance += range.ReverseTree(models.distance[slot - 4], bits);
                else distance += (range.Direct(bits - 4) << 4) | range.ReverseTree(models.alignment, 4);
                rep[0] = distance;
            }
        }
        if (!range.valid || rep[0] >= dictionary || rep[0] >= pos || length > outputSize - pos) return false;
        while (length--) {
            output[pos] = output[pos - rep[0] - 1];
            ++pos;
        }
    }
    return range.valid && pos == outputSize;
}

static NSData *PSDecodeVZip(NSData *data, NSUInteger size)
{
    if (data.length < 22 || size > PSMaxChunk) return nil;
    const uint8_t *bytes = (const uint8_t *)data.bytes;
    const uint8_t *footer = bytes + data.length - 10;
    if (bytes[2] != 'a' || PSReadLE(footer + 4, 4) != size || PSReadLE(footer + 8, 2) != 0x767a) return nil;
    NSMutableData *output = [NSMutableData dataWithLength:size];
    if (!PSLzmaDecode(bytes + 7, bytes + 12, data.length - 22, (uint8_t *)output.mutableBytes, size) ||
        crc32(0, (const Bytef *)output.bytes, (uInt)size) != PSReadLE(footer, 4)) return nil;
    return output;
}

static NSString *PSSafeRelativePath(NSString *name)
{
    NSString *normalized = [name stringByReplacingOccurrencesOfString:@"\\" withString:@"/"];
    if (!normalized.length || normalized.length > 4096 || [normalized hasPrefix:@"/"] ||
        [normalized rangeOfCharacterFromSet:NSCharacterSet.controlCharacterSet].location != NSNotFound ||
        [normalized containsString:@":"]) return nil;
    NSMutableArray<NSString *> *parts = [NSMutableArray array];
    for (NSString *part in [normalized componentsSeparatedByString:@"/"]) {
        if ([part isEqualToString:@".."] || part.length > 255) return nil;
        if (part.length && ![part isEqualToString:@"."]) [parts addObject:part];
    }
    return parts.count ? [parts componentsJoinedByString:@"/"] : nil;
}

static uint32_t PSSignature(NSData *data)
{
    return data.length >= 4 ? (uint32_t)PSReadLE((const uint8_t *)data.bytes, 4) : 0;
}

static NSArray<NSDictionary *> *PSZipEntries(NSData *archive)
{
    const uint8_t *bytes = (const uint8_t *)archive.bytes;
    NSUInteger size = archive.length;
    if (size < 22 || size > PSMaxArchive) return nil;
    NSUInteger eocd = size - 22;
    const NSUInteger earliest = eocd > 65535 ? eocd - 65535 : 0;
    while (PSReadLE(bytes + eocd, 4) != 0x06054b50 ||
           PSReadLE(bytes + eocd + 20, 2) != size - eocd - 22) {
        if (eocd == earliest) return nil;
        --eocd;
    }
    NSUInteger count = PSReadLE(bytes + eocd + 10, 2);
    NSUInteger offset = PSReadLE(bytes + eocd + 16, 4);
    NSUInteger directoryLength = PSReadLE(bytes + eocd + 12, 4);
    if (!count || count > 16384 || PSReadLE(bytes + eocd + 4, 4) != 0 ||
        PSReadLE(bytes + eocd + 8, 2) != count || offset > eocd || directoryLength != eocd - offset)
        return nil;
    const NSUInteger dataEnd = offset;
    NSMutableArray *entries = [NSMutableArray arrayWithCapacity:count];
    NSUInteger total = 0;
    for (NSUInteger index = 0; index < count; ++index) {
        if (eocd - offset < 46 || PSReadLE(bytes + offset, 4) != 0x02014b50) return nil;
        const uint8_t *entry = bytes + offset;
        NSUInteger nameSize = PSReadLE(entry + 28, 2);
        NSUInteger entrySize = 46 + nameSize + PSReadLE(entry + 30, 2) + PSReadLE(entry + 32, 2);
        NSUInteger local = PSReadLE(entry + 42, 4);
        NSUInteger packed = PSReadLE(entry + 20, 4), unpacked = PSReadLE(entry + 24, 4);
        unsigned flags = (unsigned)PSReadLE(entry + 8, 2), method = (unsigned)PSReadLE(entry + 10, 2);
        uint32_t attrs = (uint32_t)PSReadLE(entry + 38, 4);
        if (entrySize > eocd - offset || !nameSize || local > dataEnd || dataEnd - local < 30 ||
            (flags & 0x2041) || (method != 0 && method != 8) || PSReadLE(entry + 34, 2) != 0 ||
            ((attrs >> 16) & 0170000) == 0120000 || unpacked > PSMaxArchive - total ||
            PSReadLE(bytes + local, 4) != 0x04034b50 || PSReadLE(bytes + local + 8, 2) != method ||
            PSReadLE(bytes + local + 6, 2) != flags || PSReadLE(bytes + local + 26, 2) != nameSize)
            return nil;
        NSUInteger start = local + 30 + nameSize + PSReadLE(bytes + local + 28, 2);
        if (start > dataEnd || packed > dataEnd - start ||
            __builtin_memcmp(bytes + local + 30, entry + 46, nameSize) != 0) return nil;
        NSString *name = [[NSString alloc] initWithBytes:entry + 46 length:nameSize encoding:NSUTF8StringEncoding];
        NSString *safe = PSSafeRelativePath(name);
        if (!safe) return nil;
        [entries addObject:@{@"name": safe, @"offset": @(start), @"packed": @(packed), @"size": @(unpacked),
                             @"method": @(method), @"crc": @(PSReadLE(entry + 16, 4)),
                             @"directory": @([name hasSuffix:@"/"] || [name hasSuffix:@"\\"] || (attrs & 16) != 0)}];
        total += unpacked;
        offset += entrySize;
    }
    return offset == eocd ? entries : nil;
}

static NSData *PSZipEntryData(NSData *archive, NSDictionary *entry, NSUInteger limit)
{
    NSUInteger size = [entry[@"size"] unsignedIntegerValue];
    if (!entry || size > limit || [entry[@"directory"] boolValue]) return nil;
    NSData *packed = [archive subdataWithRange:NSMakeRange([entry[@"offset"] unsignedIntegerValue],
                                                          [entry[@"packed"] unsignedIntegerValue])];
    NSData *data = [entry[@"method"] unsignedIntValue] == 0 ? packed : PSInflate(packed, size, -MAX_WBITS, limit);
    return data && data.length == size && crc32(0, (const Bytef *)data.bytes, (uInt)size) == [entry[@"crc"] unsignedIntValue]
        ? data : nil;
}

static NSData *PSFirstZIPEntry(NSData *archive, NSUInteger limit)
{
    NSDictionary *entry = PSZipEntries(archive).firstObject;
    if (entry) return PSZipEntryData(archive, entry, limit);
    if (archive.length < 30 || PSSignature(archive) != 0x04034b50) return nil;
    const uint8_t *bytes = (const uint8_t *)archive.bytes;
    unsigned flags = (unsigned)PSReadLE(bytes + 6, 2);
    unsigned method = (unsigned)PSReadLE(bytes + 8, 2);
    NSUInteger packed = PSReadLE(bytes + 18, 4), size = PSReadLE(bytes + 22, 4);
    NSUInteger offset = 30 + PSReadLE(bytes + 26, 2) + PSReadLE(bytes + 28, 2);
    if ((flags & 0x2049) || (method != 0 && method != 8) || offset > archive.length ||
        packed > archive.length - offset || size > limit) return nil;
    return PSZipEntryData(archive, @{@"offset": @(offset), @"packed": @(packed), @"size": @(size),
                                   @"method": @(method), @"crc": @(PSReadLE(bytes + 14, 4))}, limit);
}

static NSData *PSDecodeVZstd(NSData *data, NSUInteger size)
{
    NSMutableData *output = [NSMutableData dataWithLength:size];
    if (!output || !PSZstdDecode(data.bytes, data.length, output.mutableBytes, size)) return nil;
    return output;
}

static NSData *PSUnpackChunk(NSData *data, NSUInteger size)
{
    if (!data || size > PSMaxChunk) return nil;
    const uint32_t signature = PSSignature(data);
    if (signature == 0x615a5356 || signature == 0xfd2fb528)
        return PSDecodeVZstd(data, size);
    if (signature == 0x04034b50)
        return PSFirstZIPEntry(data, size);
    if (data.length >= 2 && PSReadLE((const uint8_t *)data.bytes, 2) == 0x5a56)
        return PSDecodeVZip(data, size);
    if (data.length == size) return data;
    if (data.length > 6 && signature == 0x587a37fd) {
        NSMutableData *output = [NSMutableData dataWithLength:size + 1];
        if (compression_decode_buffer((uint8_t *)output.mutableBytes, output.length,
                                      (const uint8_t *)data.bytes, data.length, NULL, COMPRESSION_LZMA) != size) return nil;
        output.length = size;
        return output;
    }
    return PSInflate(data, size, MAX_WBITS, PSMaxChunk) ?: PSInflate(data, size, -MAX_WBITS, PSMaxChunk);
}

static NSString *PSManifestPath(NSString *name, NSData *key, BOOL encrypted)
{
    if (!name.length) return nil;
    NSData *decodedBase64 = [[NSData alloc] initWithBase64EncodedString:name
                                                                options:NSDataBase64DecodingIgnoreUnknownCharacters];
    NSData *plain = PSSteamSymmetricDecrypt(decodedBase64, key);
    if (plain.length) {
        NSUInteger length = plain.length;
        const uint8_t *bytes = (const uint8_t *)plain.bytes;
        while (length && bytes[length - 1] == 0) --length;
        NSString *decoded = [[NSString alloc] initWithBytes:bytes length:length encoding:NSUTF8StringEncoding];
        NSString *safe = PSSafeRelativePath(decoded);
        if (safe) return safe;
    }
    return encrypted ? nil : PSSafeRelativePath(name);
}

static NSArray<NSDictionary *> *PSManifestFiles(NSData *data, NSData *key, uint64_t manifestID)
{
    if (PSSignature(data) == 0x04034b50)
        data = PSFirstZIPEntry(data, PSMaxManifest);
    if (data.length < 8 || data.length > PSMaxManifest || PSSignature(data) != 0x71f617d0) return nil;
    const uint8_t *bytes = (const uint8_t *)data.bytes;
    NSUInteger payloadLength = PSReadLE(bytes + 4, 4);
    if (payloadLength > data.length - 8) return nil;
    PSFields *payload = PBReadFields([data subdataWithRange:NSMakeRange(8, payloadLength)]);
    if (!payload) return nil;

    BOOL filenamesEncrypted = NO;
    NSUInteger end = 8 + payloadLength;
    if (data.length - end >= 8 && PSReadLE(bytes + end, 4) == 0x1f4812be) {
        NSUInteger metaLength = PSReadLE(bytes + end + 4, 4);
        if (metaLength > data.length - end - 8) return nil;
        PSFields *meta = PBReadFields([data subdataWithRange:NSMakeRange(end + 8, metaLength)]);
        if (!meta || (PBNumber(meta, 1) && PBNumber(meta, 1) != PSDepotID) ||
            (PBNumber(meta, 2) && PBNumber(meta, 2) != manifestID)) return nil;
        filenamesEncrypted = PBNumber(meta, 4) != 0;
    }

    NSMutableArray *files = [NSMutableArray array];
    NSMutableSet *paths = [NSMutableSet set];
    uint64_t total = 0;
    for (id mapping in payload[@1]) {
        if (![mapping isKindOfClass:NSData.class]) return nil;
        PSFields *file = PBReadFields(mapping);
        if (!file) return nil;
        if (PBNumber(file, 3) & 0x40) continue;
        if (PBString(file, 7).length || (PBNumber(file, 3) & 0x200)) return nil;
        NSString *path = PSManifestPath(PBString(file, 1), key, filenamesEncrypted);
        NSString *pathKey = path.precomposedStringWithCanonicalMapping.lowercaseString;
        uint64_t size = PBNumber(file, 2);
        if (!path || [paths containsObject:pathKey] || size > PSMaxArchive - total) return nil;
        [paths addObject:pathKey];
        total += size;
        NSMutableArray *chunks = [NSMutableArray array];
        for (id packed in file[@6]) {
            if (![packed isKindOfClass:NSData.class]) return nil;
            PSFields *chunk = PBReadFields(packed);
            NSData *sha = PBData(chunk, 1);
            uint64_t offset = PBNumber(chunk, 3), length = PBNumber(chunk, 4), compressed = PBNumber(chunk, 5);
            if (sha.length != CC_SHA1_DIGEST_LENGTH || !length || length > PSMaxChunk ||
                compressed > PSMaxChunk || offset > size || length > size - offset) return nil;
            [chunks addObject:@{@"sha": sha, @"offset": @(offset), @"size": @(length), @"packed": @(compressed)}];
        }
        [chunks sortUsingComparator:^NSComparisonResult(NSDictionary *a, NSDictionary *b) {
            return [a[@"offset"] compare:b[@"offset"]];
        }];
        uint64_t nextOffset = 0;
        for (NSDictionary *chunk in chunks) {
            if ([chunk[@"offset"] unsignedLongLongValue] != nextOffset) return nil;
            nextOffset += [chunk[@"size"] unsignedLongLongValue];
        }
        if (nextOffset != size) return nil;
        [files addObject:@{@"path": path, @"size": @(size), @"chunks": chunks}];
    }
    return files.count ? files : nil;
}



@interface PSSteamDownload : NSObject
@property(nonatomic, strong) NSURLSession *network;
@property(nonatomic, copy) PSProgress progress;
@property(nonatomic, copy) PSAuthCompletion completion;
@property(atomic) BOOL cancelled;
@property(atomic) BOOL installed;
@end
@implementation PSSteamDownload
@end

static bool PSDownloadStopped(PSSteamDownload *operation, const std::atomic<bool> *failed)
{
    return (failed && failed->load()) || operation.cancelled;
}

static NSData *PSDownloadData(PSSteamDownload *operation, NSURLRequest *request, NSUInteger limit,
                              const std::atomic<bool> *failed = nullptr)
{
    if (!request || PSDownloadStopped(operation, failed)) return nil;
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block NSData *data = nil;
    NSURLSessionDownloadTask *task;
    // Serialize task creation with the cancellation flag set before session invalidation.
    @synchronized (operation) {
        if (PSDownloadStopped(operation, failed)) return nil;
        // Download tasks keep untrusted response bodies off the heap until their sizes are known.
        task = [operation.network downloadTaskWithRequest:request
               completionHandler:^(NSURL *location, NSURLResponse *response, NSError *error) {
            NSHTTPURLResponse *http = (NSHTTPURLResponse *)response;
            if (!error && http.statusCode >= 200 && http.statusCode < 300 && location) {
                NSNumber *size = nil;
                if ([location getResourceValue:&size forKey:NSURLFileSizeKey error:NULL] &&
                    size && size.unsignedLongLongValue <= limit)
                    data = [NSData dataWithContentsOfURL:location options:NSDataReadingMappedIfSafe error:NULL];
            }
            dispatch_semaphore_signal(done);
        }];
        if (!task) return nil;
        [task resume];
    }
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(185);
    while (!PSDownloadStopped(operation, failed) && std::chrono::steady_clock::now() < deadline) {
        if (dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 100 * NSEC_PER_MSEC)) == 0)
            return PSDownloadStopped(operation, failed) ? nil : data;
    }
    [task cancel];
    return nil;
}

static NSDictionary *PSGetJSON(PSSteamDownload *operation, NSString *endpoint)
{
    NSURL *url = [NSURL URLWithString:endpoint];
    return url ? PSJSON(PSDownloadData(operation, [NSURLRequest requestWithURL:url], 2 * 1024 * 1024)) : nil;
}

static BOOL PSHostUnder(NSString *host, NSString *domain)
{
    return [host isEqualToString:domain] || [host hasSuffix:[@"." stringByAppendingString:domain]];
}

static NSURL *PSHostURL(NSString *scheme, NSString *endpoint, NSString *path)
{
    if (!endpoint.length || [endpoint rangeOfCharacterFromSet:
        [[NSCharacterSet characterSetWithCharactersInString:@"abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.-:"] invertedSet]].location
        != NSNotFound) return nil;
    return [NSURL URLWithString:[NSString stringWithFormat:@"%@://%@%@", scheme, endpoint, path]];
}

static NSArray<NSURL *> *PSCMEndpoints(PSSteamDownload *operation)
{
    NSDictionary *json = PSGetJSON(operation,
        @"https://api.steampowered.com/ISteamDirectory/GetCMListForConnect/v1/?cellid=0&cmtype=websockets");
    NSDictionary *response = PSDictionary(json[@"response"]);
    NSMutableArray *urls = [NSMutableArray array];
    for (id value in PSArray(response[@"serverlist"])) {
        NSDictionary *entry = PSDictionary(value);
        NSString *endpoint = PSString(entry[@"endpoint"]) ?: PSString(value);
        NSURL *url = PSHostURL(@"wss", endpoint, @"/cmsocket/");
        NSString *host = url.host.lowercaseString;
        if (PSHostUnder(host, @"steamserver.net") || PSHostUnder(host, @"steampowered.com") ||
            PSHostUnder(host, @"steamcontent.com")) {
            [urls addObject:url];
            if (urls.count == 3) break;
        }
    }
    return urls;
}

static NSData *PSCMFrame(uint32_t message, uint64_t steamID, uint64_t sessionID, uint64_t job,
                         NSString *method, NSData *payload)
{
    NSMutableData *header = [NSMutableData data];
    if (steamID) PBWriteFixed64(header, 1, steamID);
    PBWriteVarint(header, 2, sessionID);
    if (job) PBWriteFixed64(header, 10, job);
    if (method) PBWriteString(header, 12, method);
    NSMutableData *frame = [NSMutableData data];
    PSWriteLE(frame, message | 0x80000000u, 4);
    PSWriteLE(frame, header.length, 4);
    [frame appendData:header];
    [frame appendData:payload];
    return frame;
}

static BOOL PSCMCollect(NSData *frame, NSMutableArray<NSDictionary *> *messages,
                        unsigned depth, NSUInteger &budget)
{
    if (frame.length < 8 || frame.length > budget || depth > 4 || messages.count >= 4096) return NO;
    budget -= frame.length;
    const uint8_t *bytes = (const uint8_t *)frame.bytes;
    uint32_t message = (uint32_t)PSReadLE(bytes, 4);
    if (!(message & 0x80000000u)) return YES;
    message &= 0x7fffffffu;
    NSUInteger headerLength = PSReadLE(bytes + 4, 4);
    if (headerLength > frame.length - 8) return NO;
    NSUInteger payloadOffset = 8 + headerLength;
    NSData *payload = [frame subdataWithRange:NSMakeRange(payloadOffset, frame.length - payloadOffset)];
    if (message != 1) {
        [messages addObject:@{@"message": @(message), @"body": payload,
            @"header": [frame subdataWithRange:NSMakeRange(8, headerLength)]}];
        return YES;
    }
    PSFields *multi = PBReadFields(payload);
    NSData *body = PBData(multi, 2);
    uint64_t expandedSize = PBNumber(multi, 1);
    if (expandedSize) {
        if (expandedSize > budget) return NO;
        body = PSInflate(body, (NSUInteger)expandedSize, 16 + MAX_WBITS, PSMaxManifest);
    }
    if (!body) return NO;
    const uint8_t *raw = (const uint8_t *)body.bytes;
    NSUInteger offset = 0;
    while (offset < body.length) {
        if (body.length - offset < 4) return NO;
        NSUInteger size = PSReadLE(raw + offset, 4);
        offset += 4;
        if (size > body.length - offset ||
            !PSCMCollect([body subdataWithRange:NSMakeRange(offset, size)], messages, depth + 1, budget)) return NO;
        offset += size;
    }
    return YES;
}

API_AVAILABLE(ios(13.0))
static BOOL PSCMSend(NSURLSessionWebSocketTask *socket, NSData *frame)
{
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block BOOL sent = NO;
    [socket sendMessage:[[NSURLSessionWebSocketMessage alloc] initWithData:frame] completionHandler:^(NSError *error) {
        sent = error == nil;
        dispatch_semaphore_signal(done);
    }];
    return dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 20LL * NSEC_PER_SEC)) == 0 && sent;
}

API_AVAILABLE(ios(13.0))
static NSDictionary *PSCMReceive(PSSteamDownload *operation, NSURLSessionWebSocketTask *socket,
                                  uint32_t wanted, uint64_t job)
{
    dispatch_time_t deadline = dispatch_time(DISPATCH_TIME_NOW, 25LL * NSEC_PER_SEC);
    for (unsigned attempts = 0; attempts < 128 && !operation.cancelled; ++attempts) {
        dispatch_semaphore_t done = dispatch_semaphore_create(0);
        __block NSData *frame = nil;
        [socket receiveMessageWithCompletionHandler:^(NSURLSessionWebSocketMessage *message, NSError *error) {
            if (!error && message.type == NSURLSessionWebSocketMessageTypeData) frame = message.data;
            dispatch_semaphore_signal(done);
        }];
        if (dispatch_semaphore_wait(done, deadline) || !frame) return nil;
        NSMutableArray *messages = [NSMutableArray array];
        NSUInteger budget = PSMaxManifest;
        if (!PSCMCollect(frame, messages, 0, budget)) return nil;
        for (NSDictionary *message in messages) {
            uint32_t number = [message[@"message"] unsignedIntValue];
            // 147 is ServiceMethodResponse. Also accept a correlated 152.
            if (number != wanted && !(wanted == 147 && number == 152)) continue;
            PSFields *header = PBReadFields(message[@"header"]);
            if (!header || (job && PBNumber(header, 11) != job)) continue;
            PSFields *body = PBReadFields(message[@"body"]);
            if (body) return @{@"header": header, @"body": body};
        }
    }
    return nil;
}

static NSData *PSMachineID(void)
{
    // Steam's binary KeyValues MessageObject contains three machine identifiers.
    // Derive a stable installation identity without reading device hardware identifiers.
    NSUserDefaults *defaults = NSUserDefaults.standardUserDefaults;
    NSString *seed = [defaults stringForKey:@"PSSteamCMInstallationIDV1"];
    if (!seed.length) {
        seed = NSUUID.UUID.UUIDString;
        [defaults setObject:seed forKey:@"PSSteamCMInstallationIDV1"];
    }
    NSMutableData *result = [NSMutableData data];
    const char root[] = "MessageObject";
    PSWriteLE(result, 0, 1);
    [result appendBytes:root length:sizeof(root)];
    for (NSString *name in @[@"BB3", @"FF2", @"3B3"]) {
        NSData *value = [[seed stringByAppendingString:name] dataUsingEncoding:NSUTF8StringEncoding];
        uint8_t hash[CC_SHA1_DIGEST_LENGTH];
        CC_SHA1(value.bytes, (CC_LONG)value.length, hash);
        NSString *hex = PSShaHex([NSData dataWithBytes:hash length:sizeof(hash)]);
        PSWriteLE(result, 1, 1);
        [result appendBytes:name.UTF8String length:name.length + 1];
        [result appendBytes:hex.UTF8String length:hex.length + 1];
    }
    PSWriteLE(result, 8, 1);
    PSWriteLE(result, 8, 1);
    return result;
}

API_AVAILABLE(ios(13.0))
static NSDictionary *PSCMGetAccess(PSSteamDownload *operation, NSURLSessionWebSocketTask *socket,
                                    NSString *account, NSString *token, uint64_t steamID, uint64_t manifestID,
                                    NSString **errorText)
{
    NSMutableData *hello = [NSMutableData data];
    PBWriteVarint(hello, 1, 65580);
    if (!PSCMSend(socket, PSCMFrame(9805, 0, 0, 0, nil, hello))) return nil;

    NSMutableData *logon = [NSMutableData data];
    PBWriteVarint(logon, 1, 65580);
    PBWriteVarint(logon, 5, 1771);
    PBWriteVarint(logon, 7, 16);
    PBWriteVarint(logon, 8, 1);
    PBWriteBytes(logon, 30, PSMachineID());
    PBWriteString(logon, 50, account);
    PBWriteString(logon, 108, token);
    if (!PSCMSend(socket, PSCMFrame(5514, steamID, 0, 0, nil, logon))) return nil;
    NSDictionary *reply = PSCMReceive(operation, socket, 751, 0);
    if (!reply) return nil;
    uint64_t result = PBNumber(reply[@"body"], 1);
    if (result != 1) {
        *errorText = [NSString stringWithFormat:@"Steam 登录会话无法连接内容服务器。%@", PSErrorResult(result)];
        return nil;
    }
    uint64_t sessionID = PBNumber(reply[@"header"], 2);
    if (!sessionID) return nil;

    NSMutableData *keyRequest = [NSMutableData data];
    PBWriteVarint(keyRequest, 1, PSDepotID);
    PBWriteVarint(keyRequest, 2, PSAppID);
    if (!PSCMSend(socket, PSCMFrame(5438, steamID, sessionID, 2, nil, keyRequest))) return nil;
    reply = PSCMReceive(operation, socket, 5439, 2);
    if (!reply) return nil;
    result = PBNumber(reply[@"body"], 1);
    if (result != 1) {
        *errorText = result == 15 ? @"当前 Steam 账号未拥有《深空当铺》正版游戏，无法获取创意工坊解密密钥。"
                                  : PSErrorResult(result);
        return nil;
    }
    NSData *key = PBData(reply[@"body"], 3);
    if (key.length != 32 || PBNumber(reply[@"body"], 2) != PSDepotID) {
        *errorText = @"Steam 返回了无效的创意工坊解密密钥。";
        return nil;
    }

    NSMutableData *manifest = [NSMutableData data];
    PBWriteVarint(manifest, 1, PSAppID);
    PBWriteVarint(manifest, 2, PSDepotID);
    PBWriteVarint(manifest, 3, manifestID);
    NSMutableData *publicManifest = [manifest mutableCopy];
    PBWriteString(publicManifest, 4, @"public");
    if (!PSCMSend(socket, PSCMFrame(151, steamID, sessionID, 1,
                 @"ContentServerDirectory.GetManifestRequestCode#1", publicManifest))) return nil;
    reply = PSCMReceive(operation, socket, 147, 1);
    if (!reply) return nil;
    result = PBNumber(reply[@"header"], 13);
    uint64_t requestCode = PBNumber(reply[@"body"], 1);
    // The default public branch is also represented by an absent branch field.
    if (!requestCode && (result == 0 || result == 1 || result == 8 || result == 9)) {
        if (!PSCMSend(socket, PSCMFrame(151, steamID, sessionID, 3,
                     @"ContentServerDirectory.GetManifestRequestCode#1", manifest))) return nil;
        reply = PSCMReceive(operation, socket, 147, 3);
        if (!reply) return nil;
        result = PBNumber(reply[@"header"], 13);
        requestCode = PBNumber(reply[@"body"], 1);
    }
    if ((result && result != 1) || !requestCode) {
        *errorText = result && result != 1 ? PSErrorResult(result) : @"Steam 未授权下载此创意工坊清单。";
        return nil;
    }
    return @{@"key": key, @"requestCode": @(requestCode)};
}

API_AVAILABLE(ios(13.0))
static NSDictionary *PSGetDepotAccess(PSSteamDownload *operation, NSString *account, NSString *token,
                                      uint64_t steamID, uint64_t manifestID, NSString **errorText)
{
    for (NSURL *url in PSCMEndpoints(operation)) {
        if (operation.cancelled) return nil;
        NSURLSessionWebSocketTask *socket = [operation.network webSocketTaskWithURL:url];
        socket.maximumMessageSize = PSMaxManifest;
        [socket resume];
        NSDictionary *access = PSCMGetAccess(operation, socket, account, token, steamID, manifestID, errorText);
        [socket cancelWithCloseCode:NSURLSessionWebSocketCloseCodeNormalClosure reason:nil];
        if (access || *errorText) return access;
    }
    *errorText = PSNetworkError;
    return nil;
}

static NSArray<NSString *> *PSContentHosts(PSSteamDownload *operation)
{
    NSDictionary *json = PSGetJSON(operation,
        @"https://api.steampowered.com/IContentServerDirectoryService/GetServersForSteamPipe/v1/?cell_id=0");
    NSMutableOrderedSet<NSString *> *hosts = [NSMutableOrderedSet orderedSet];
    for (id value in PSArray(PSDictionary(json[@"response"])[@"servers"])) {
        NSDictionary *server = PSDictionary(value);
        NSString *support = PSString(server[@"https_support"]);
        if (support.length && ![support isEqualToString:@"mandatory"] && ![support isEqualToString:@"optional"]) continue;
        if ([server[@"use_as_proxy"] respondsToSelector:@selector(boolValue)] && [server[@"use_as_proxy"] boolValue]) continue;
        NSString *host = PSString(server[@"vhost"]) ?: PSString(server[@"host"]);
        NSString *hostname = PSHostURL(@"https", host, @"/").host.lowercaseString;
        if (!PSHostUnder(hostname, @"steamcontent.com")) continue;
        [hosts addObject:host];
    }
    NSMutableArray *selected = [NSMutableArray array];
    for (NSString *host in hosts)
        if ([host.lowercaseString hasPrefix:@"cache"] && selected.count < 6) [selected addObject:host];
    for (NSString *host in hosts)
        if (selected.count < 6 && ![selected containsObject:host]) [selected addObject:host];
    return selected;
}

static void PSReport(PSSteamDownload *operation, float fraction, NSString *status)
{
    if (!operation.progress) return;
    dispatch_async(dispatch_get_main_queue(), ^{
        if (!operation.cancelled) operation.progress(fraction, status);
    });
}

static void PSOnMain(dispatch_block_t work)
{
    if (NSThread.isMainThread) work();
    else dispatch_async(dispatch_get_main_queue(), work);
}

static NSData *PSFetchCDN(PSSteamDownload *operation, NSString *host, NSString *path, NSUInteger limit,
                          const std::atomic<bool> *failed = nullptr)
{
    NSURL *url = PSHostURL(@"https", host, path);
    return url ? PSDownloadData(operation, [NSURLRequest requestWithURL:url], limit, failed) : nil;
}

static NSData *PSFetchChunk(PSSteamDownload *operation, NSArray<NSString *> *hosts, NSDictionary *chunk,
                             NSData *key, const std::atomic<bool> *failed)
{
    NSData *sha = chunk[@"sha"];
    NSUInteger size = [chunk[@"size"] unsignedIntegerValue];
    NSUInteger packed = [chunk[@"packed"] unsignedIntegerValue];
    NSString *path = [NSString stringWithFormat:@"/depot/%u/chunk/%@", PSDepotID, PSShaHex(sha)];
    for (NSString *host in hosts) {
        @autoreleasepool {
            if (PSDownloadStopped(operation, failed)) return nil;
            NSData *encrypted = PSFetchCDN(operation, host, path, PSMaxChunk, failed);
            if (PSDownloadStopped(operation, failed)) return nil;
            if (packed && encrypted.length != packed) continue;
            NSData *decrypted = PSSteamSymmetricDecrypt(encrypted, key);
            NSData *data = PSUnpackChunk(decrypted, size);
            uint8_t actual[CC_SHA1_DIGEST_LENGTH];
            if (data && data.length == size) {
                CC_SHA1(data.bytes, (CC_LONG)data.length, actual);
                if (__builtin_memcmp(actual, sha.bytes, sizeof(actual)) == 0) return data;
            }
        }
    }
    return nil;
}

static BOOL PSCreateParent(NSURL *file)
{
    return [[NSFileManager defaultManager] createDirectoryAtURL:file.URLByDeletingLastPathComponent
                                  withIntermediateDirectories:YES attributes:nil error:NULL];
}

static BOOL PSWriteDepot(PSSteamDownload *operation, NSArray<NSDictionary *> *files, NSArray<NSString *> *hosts,
                         NSData *key, NSURL *staging, NSString **errorText)
{
    NSString *const pathConflict = @"创意工坊清单包含冲突的文件路径。";
    NSString *const writeError = @"无法将创意工坊文件写入暂存目录。";
    uint64_t total = 0;
    NSMutableArray<NSDictionary *> *work = [NSMutableArray array];
    NSFileManager *manager = NSFileManager.defaultManager;
    for (NSDictionary *file in files) {
        if (operation.cancelled) return NO;
        NSURL *destination = [staging URLByAppendingPathComponent:file[@"path"]];
        if (!PSCreateParent(destination) || [manager fileExistsAtPath:destination.path]) {
            *errorText = pathConflict;
            return NO;
        }
        int fd = open(destination.path.fileSystemRepresentation, O_CREAT | O_EXCL | O_WRONLY | O_NOFOLLOW, 0644);
        if (fd < 0) {
            *errorText = errno == EEXIST ? pathConflict : writeError;
            return NO;
        }
        if (close(fd) != 0) {
            *errorText = writeError;
            return NO;
        }
        total += [file[@"size"] unsignedLongLongValue];
        for (NSDictionary *chunk in file[@"chunks"]) {
            [work addObject:@{@"destination": destination, @"chunk": chunk}];
        }
    }

    std::atomic<bool> failed(false);
    auto *const failure = &failed;
    __block os_unfair_lock lock = OS_UNFAIR_LOCK_INIT;
    __block uint64_t written = 0;
    __block NSUInteger lastPercent = 10;
    __block NSString *firstError = nil;
    dispatch_semaphore_t slots = dispatch_semaphore_create(PSMaxConcurrentChunks);
    dispatch_group_t group = dispatch_group_create();
    dispatch_queue_t queue = dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0);
    for (NSDictionary *item in work) {
        dispatch_semaphore_wait(slots, DISPATCH_TIME_FOREVER);
        if (PSDownloadStopped(operation, failure)) {
            failed.store(true);
            dispatch_semaphore_signal(slots);
            break;
        }
        dispatch_group_async(group, queue, ^{
            @autoreleasepool {
                if (!PSDownloadStopped(operation, failure)) {
                    NSDictionary *chunk = item[@"chunk"];
                    NSData *data = PSFetchChunk(operation, hosts, chunk, key, failure);
                    NSString *chunkError = nil;
                    if (!data) {
                        chunkError = @"创意工坊数据块下载或校验失败。请检查网络或 Steam 加速器后重试。";
                    } else if (!PSDownloadStopped(operation, failure)) {
                        NSURL *destination = item[@"destination"];
                        int fd = open(destination.path.fileSystemRepresentation, O_WRONLY | O_NOFOLLOW);
                        if (fd < 0) {
                            chunkError = writeError;
                        } else {
                            // Manifest validation guarantees non-overlapping ranges within each file.
                            off_t offset = (off_t)[chunk[@"offset"] unsignedLongLongValue];
                            const uint8_t *bytes = (const uint8_t *)data.bytes;
                            NSUInteger chunkWritten = 0;
                            while (chunkWritten < data.length && !PSDownloadStopped(operation, failure)) {
                                ssize_t count = pwrite(fd, bytes + chunkWritten, data.length - chunkWritten,
                                                       offset + (off_t)chunkWritten);
                                if (count < 0 && errno == EINTR) continue;
                                if (count <= 0) break;
                                chunkWritten += (NSUInteger)count;
                            }
                            if (close(fd) != 0 || chunkWritten != data.length) chunkError = writeError;
                        }
                    }

                    os_unfair_lock_lock(&lock);
                    if (!PSDownloadStopped(operation, failure)) {
                        if (chunkError) {
                            firstError = chunkError;
                            failure->store(true);
                        } else {
                            written += data.length;
                            NSUInteger percent = 10 + (NSUInteger)(85 * written / total);
                            if (percent > lastPercent) {
                                lastPercent = percent;
                                PSReport(operation, percent / 100.0f, @"正在下载创意工坊内容…");
                            }
                        }
                    }
                    os_unfair_lock_unlock(&lock);
                }
                if (operation.cancelled) failure->store(true);
            }
            dispatch_semaphore_signal(slots);
        });
    }
    dispatch_group_wait(group, DISPATCH_TIME_FOREVER);
    if (operation.cancelled) return NO;
    if (failed.load()) {
        *errorText = firstError;
        return NO;
    }
    return YES;
}



static BOOL PSExtractWorkshopZIP(PSSteamDownload *operation, NSData *archive, NSURL *destination)
{
    NSArray<NSDictionary *> *entries = PSZipEntries(archive);
    if (!entries.count) return NO;
    NSFileManager *manager = NSFileManager.defaultManager;
    NSMutableSet *entryNames = [NSMutableSet set];
    for (NSDictionary *entry in entries) {
        @autoreleasepool {
            if (operation.cancelled) return NO;
            NSString *name = entry[@"name"];
            NSString *pathKey = name.precomposedStringWithCanonicalMapping.lowercaseString;
            if ([entryNames containsObject:pathKey]) return NO;
            [entryNames addObject:pathKey];
            NSURL *file = [destination URLByAppendingPathComponent:name];
            if ([entry[@"directory"] boolValue]) {
                if (![manager createDirectoryAtURL:file withIntermediateDirectories:YES attributes:nil error:NULL]) return NO;
            } else {
                NSData *data = PSZipEntryData(archive, entry, PSMaxArchive);
                if (!data || !PSCreateParent(file) || [manager fileExistsAtPath:file.path] ||
                    ![data writeToURL:file options:NSDataWritingAtomic error:NULL]) return NO;
            }
        }
    }
    return YES;
}

@interface PSSteamModManifestParser : NSObject <NSXMLParserDelegate>
@property(nonatomic, copy) NSString *modID;
@property(nonatomic, strong) NSMutableString *characters;
@property(nonatomic) NSUInteger depth;
@property(nonatomic) NSUInteger idDepth;
@end
@implementation PSSteamModManifestParser
- (void)parser:(NSXMLParser *)parser didStartElement:(NSString *)element namespaceURI:(NSString *)uri
 qualifiedName:(NSString *)qualifiedName attributes:(NSDictionary<NSString *, NSString *> *)attributes
{
    ++self.depth;
    if (!self.modID && self.idDepth == 0 && [element caseInsensitiveCompare:@"ID"] == NSOrderedSame) {
        self.idDepth = self.depth;
        self.characters = [NSMutableString string];
    }
}
- (void)parser:(NSXMLParser *)parser foundCharacters:(NSString *)string
{
    if (self.idDepth && self.idDepth == self.depth && self.characters.length <= 256)
        [self.characters appendString:string];
}
- (void)parser:(NSXMLParser *)parser didEndElement:(NSString *)element namespaceURI:(NSString *)uri
 qualifiedName:(NSString *)qualifiedName
{
    if (self.idDepth && self.idDepth == self.depth) {
        self.modID = [self.characters stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
        self.idDepth = 0;
    }
    --self.depth;
}
- (void)parser:(NSXMLParser *)parser foundInternalEntityDeclarationWithName:(NSString *)name value:(NSString *)value
{
    [parser abortParsing];
}
@end

static NSArray<NSURL *> *PSChildren(NSURL *directory)
{
    return [NSFileManager.defaultManager contentsOfDirectoryAtURL:directory
        includingPropertiesForKeys:@[NSURLIsDirectoryKey, NSURLIsRegularFileKey]
        options:NSDirectoryEnumerationSkipsHiddenFiles error:NULL];
}

static NSURL *PSRootManifest(NSURL *directory)
{
    for (NSURL *file in PSChildren(directory)) {
        if ([file.lastPathComponent caseInsensitiveCompare:@"manifest.xml"] != NSOrderedSame) continue;
        NSNumber *regular = nil;
        if ([file getResourceValue:&regular forKey:NSURLIsRegularFileKey error:NULL] && regular.boolValue) return file;
    }
    return nil;
}

static BOOL PSCollectManifests(NSURL *directory, NSUInteger depth, NSMutableArray<NSURL *> *found)
{
    NSURL *direct = PSRootManifest(directory);
    if (direct) {
        [found addObject:direct];
        return found.count <= 1;
    }
    if (depth >= 4) return YES;
    for (NSURL *child in PSChildren(directory)) {
        if ([child.lastPathComponent isEqualToString:@"__MACOSX"]) continue;
        NSNumber *isDirectory = nil;
        if (![child getResourceValue:&isDirectory forKey:NSURLIsDirectoryKey error:NULL] || !isDirectory.boolValue) continue;
        if (!PSCollectManifests(child, depth + 1, found)) return NO;
    }
    return YES;
}

static NSURL *PSFindManifest(NSURL *directory)
{
    NSMutableArray<NSURL *> *found = [NSMutableArray array];
    if (!PSCollectManifests(directory, 0, found)) return nil;
    return found.count == 1 ? found.firstObject : nil;
}

static NSString *PSSanitizedModID(NSString *value)
{
    NSMutableString *safe = [NSMutableString string];
    for (NSUInteger i = 0; i < value.length && i < 128; ++i) {
        unichar c = [value characterAtIndex:i];
        BOOL identifier = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') || c == '-' || c == '_' || (c == '.' && safe.length);
        [safe appendFormat:@"%C", (unichar)(identifier ? c : '_')];
    }
    return [safe stringByTrimmingCharactersInSet:[NSCharacterSet characterSetWithCharactersInString:@"._-"]];
}

static NSString *PSReadModID(NSURL *manifest, NSString **errorText)
{
    NSNumber *size = nil;
    if (![manifest getResourceValue:&size forKey:NSURLFileSizeKey error:NULL] || size.unsignedLongLongValue > 1024 * 1024) {
        *errorText = @"创意工坊 manifest.xml 无法读取或文件过大。";
        return nil;
    }
    NSXMLParser *parser = [[NSXMLParser alloc] initWithContentsOfURL:manifest];
    PSSteamModManifestParser *delegate = [PSSteamModManifestParser new];
    parser.delegate = delegate;
    parser.shouldResolveExternalEntities = NO;
    if (![parser parse]) {
        *errorText = @"创意工坊 manifest.xml 格式无效。";
        return nil;
    }
    return delegate.modID;
}

static NSString *PSInstallStaging(PSSteamDownload *operation, NSURL *staging, NSURL *mods,
                                  NSString *expected, NSString *itemID, NSString **errorText)
{
    NSFileManager *manager = NSFileManager.defaultManager;
    NSURL *manifest = PSFindManifest(staging);
    if (!manifest) {
        NSArray<NSURL *> *contents = PSChildren(staging);
        NSURL *zip = contents.firstObject;
        if (contents.count == 1 && [zip.pathExtension.lowercaseString isEqualToString:@"zip"]) {
            NSNumber *size = nil;
            [zip getResourceValue:&size forKey:NSURLFileSizeKey error:NULL];
            NSData *archive = size && size.unsignedLongLongValue <= PSMaxArchive
                ? [NSData dataWithContentsOfURL:zip options:NSDataReadingMappedIfSafe error:NULL] : nil;
            if (!archive || !PSExtractWorkshopZIP(operation, archive, staging) ||
                ![manager removeItemAtURL:zip error:NULL]) {
                *errorText = @"无法解压创意工坊模组压缩包。";
                return nil;
            }
            manifest = PSFindManifest(staging);
        }
    }
    if (!manifest) {
        *errorText = @"创意工坊文件中未找到唯一的 manifest.xml。";
        return nil;
    }
    NSString *modID = PSSanitizedModID(PSReadModID(manifest, errorText));
    if (*errorText) return nil;
    if (!modID.length) modID = PSSanitizedModID(expected);
    if (!modID.length) modID = [@"steam_" stringByAppendingString:itemID];
    NSURL *destination = [mods URLByAppendingPathComponent:modID isDirectory:YES];
    NSURL *source = manifest.URLByDeletingLastPathComponent;
    @synchronized (operation) {
        if (operation.cancelled) return nil;
        BOOL exists = [manager fileExistsAtPath:destination.path];
        BOOL success = exists ? [manager replaceItemAtURL:destination withItemAtURL:source backupItemName:nil
                               options:NSFileManagerItemReplacementUsingNewMetadataOnly resultingItemURL:NULL error:NULL]
                              : [manager moveItemAtURL:source toURL:destination error:NULL];
        if (!success) {
            *errorText = @"无法将创意工坊模组安装到 Mods 目录。";
            return nil;
        }
        operation.installed = YES;
    }
    return modID;
}

API_AVAILABLE(ios(13.0))
static BOOL PSStageWorkshop(PSSteamDownload *operation, NSString *account, NSString *token,
                            uint64_t steamID, NSString *itemID, NSURL *staging, NSString **errorText)
{
    NSURL *detailsURL = [NSURL URLWithString:@"https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/"];
    NSMutableURLRequest *request = [NSMutableURLRequest requestWithURL:detailsURL];
    request.HTTPMethod = @"POST";
    request.HTTPBody = [[@"itemcount=1&publishedfileids%5B0%5D=" stringByAppendingString:itemID]
        dataUsingEncoding:NSUTF8StringEncoding];
    [request setValue:@"application/x-www-form-urlencoded" forHTTPHeaderField:@"Content-Type"];
    NSData *jsonData = PSDownloadData(operation, request, 2 * 1024 * 1024);
    NSDictionary *response = PSDictionary(PSJSON(jsonData)[@"response"]);
    NSDictionary *item = PSDictionary(PSArray(response[@"publishedfiledetails"]).firstObject);
    if (!item || PSDecimalID(item[@"result"]) != 1 || PSDecimalID(item[@"publishedfileid"]) != PSDecimalID(itemID)) {
        *errorText = jsonData ? @"无法读取此创意工坊条目，请确认条目存在且可访问。" : PSNetworkError;
        return NO;
    }
    uint64_t consumer = PSDecimalID(item[@"consumer_app_id"]);
    if (consumer && consumer != PSAppID) {
        *errorText = @"该创意工坊条目不属于《深空当铺》。";
        return NO;
    }
    NSString *legacyURL = PSString(item[@"file_url"]);
    uint64_t manifestID = PSDecimalID(item[@"hcontent_file"]);
    if (legacyURL.length) {
        NSURL *url = [NSURL URLWithString:legacyURL];
        if ([url.scheme.lowercaseString isEqualToString:@"https"] && url.host.length && !url.user && !url.password) {
            NSData *archive = PSDownloadData(operation, [NSURLRequest requestWithURL:url], PSMaxArchive);
            if (archive && PSExtractWorkshopZIP(operation, archive, staging)) return YES;
            *errorText = archive ? @"创意工坊下载文件不是有效的模组压缩包。" : PSNetworkError;
            return NO;
        }
    }
    if (!manifestID) {
        *errorText = @"该创意工坊条目无有效下载文件。";
        return NO;
    }
    PSReport(operation, 0.07f, @"正在连接 Steam 内容服务器…");
    NSDictionary *access = PSGetDepotAccess(operation, account, token, steamID, manifestID, errorText);
    if (!access) return NO;

    NSArray<NSString *> *hosts = PSContentHosts(operation);
    NSString *path = [NSString stringWithFormat:@"/depot/%u/manifest/%@/5/%@", PSDepotID,
        PSIDString(manifestID), PSIDString([access[@"requestCode"] unsignedLongLongValue])];
    NSData *key = access[@"key"];
    NSArray<NSDictionary *> *files = nil;
    BOOL gotManifestBytes = NO;
    for (NSString *host in hosts) {
        @autoreleasepool {
            NSData *manifest = PSFetchCDN(operation, host, path, PSMaxManifest);
            if (manifest.length) gotManifestBytes = YES;
            files = PSManifestFiles(manifest, key, manifestID);
            if (files) break;
        }
    }
    if (!files) {
        NSString *reason = !hosts.count ? @"无可用 CDN 节点" :
                           (!gotManifestBytes ? @"CDN 未返回清单数据" : @"清单解密或格式校验失败");
        *errorText = [NSString stringWithFormat:@"无法下载或验证创意工坊清单（%@）。请检查网络或 Steam 加速器后重试。", reason];
        return NO;
    }
    PSReport(operation, 0.10f, @"正在下载创意工坊内容…");
    return PSWriteDepot(operation, files, hosts, key, staging, errorText);
}



@interface PSSteamWorkshopClient ()
- (PSSteamAuthSession *)startAuth:(PSAuthCompletion)completion;
- (void)finishAuth:(PSSteamAuthSession *)auth error:(NSString *)error;
- (void)pollAuth:(PSSteamAuthSession *)auth delay:(NSTimeInterval)delay;
- (void)publishChallenge:(NSString *)challenge auth:(PSSteamAuthSession *)auth;
@end

@implementation PSSteamWorkshopClient {
    NSString *_accountName;
    NSString *_refreshToken;
    uint64_t _steamID64;
    PSSteamAuthSession *_auth;
    PSSteamDownload *_download;
}

+ (instancetype)sharedClient
{
    static PSSteamWorkshopClient *client;
    static dispatch_once_t once;
    dispatch_once(&once, ^{ client = [PSSteamWorkshopClient new]; });
    return client;
}

- (instancetype)init
{
    self = [super init];
    if (self) {
        NSDictionary *saved = PSLoadSession();
        _accountName = [PSString(saved[@"accountName"]) copy];
        _refreshToken = [PSString(saved[@"refreshToken"]) copy];
        _steamID64 = PSDecimalID(saved[@"steamID64"]);
        if (!_steamID64) _steamID64 = PSSteamIDFromToken(_refreshToken);
        [NSNotificationCenter.defaultCenter addObserver:self
                                               selector:@selector(applicationDidBecomeActive:)
                                                   name:UIApplicationDidBecomeActiveNotification
                                                 object:nil];
    }
    return self;
}

- (void)applicationDidBecomeActive:(NSNotification *)note
{
    (void)note;
    if (!NSThread.isMainThread) {
        dispatch_async(dispatch_get_main_queue(), ^{ [self applicationDidBecomeActive:nil]; });
        return;
    }
    PSSteamAuthSession *active = _auth;
    if (!active || !active.clientID || !active.requestID.length) return;
    if (active.waitingForForeground || !active.polling) {
        active.waitingForForeground = NO;
        active.transientFailures = 0;
        [self pollAuth:active delay:0.15];
    }
}

- (BOOL)hasAcceptedDisclaimer
{
    return [NSUserDefaults.standardUserDefaults boolForKey:PSDisclaimerKey];
}

- (BOOL)isLoggedIn
{
    return _accountName.length && _refreshToken.length && _steamID64;
}

- (NSString *)accountName
{
    return _accountName;
}

- (uint64_t)steamID64
{
    return _steamID64;
}

- (BOOL)isDownloading
{
    return _download != nil;
}

- (void)setDisclaimerAccepted:(BOOL)accepted
{
    if (!NSThread.isMainThread) {
        dispatch_async(dispatch_get_main_queue(), ^{ [self setDisclaimerAccepted:accepted]; });
        return;
    }
    [NSUserDefaults.standardUserDefaults setBool:accepted forKey:PSDisclaimerKey];
    if (!accepted) {
        [self cancelAuth];
        [self cancelDownload];
    }
}

- (void)logout
{
    if (!NSThread.isMainThread) {
        dispatch_async(dispatch_get_main_queue(), ^{ [self logout]; });
        return;
    }
    [self cancelAuth];
    [self cancelDownload];
    NSDictionary *query = PSKeychainQuery();
    SecItemDelete((__bridge CFDictionaryRef)query);
    _accountName = nil;
    _refreshToken = nil;
    _steamID64 = 0;
}

- (PSSteamAuthSession *)startAuth:(PSAuthCompletion)completion
{
    if (!self.hasAcceptedDisclaimer) {
        dispatch_async(dispatch_get_main_queue(), ^{ completion(NO, nil, @"请先阅读并接受 Steam 登录免责声明。"); });
        return nil;
    }
    [self cancelAuth];
    PSSteamAuthSession *auth = [PSSteamAuthSession new];
    auth.network = PSNetworkSession();
    auth.completion = completion;
    _auth = auth;
    __weak PSSteamAuthSession *pending = auth;
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 300LL * NSEC_PER_SEC), dispatch_get_main_queue(), ^{
        PSSteamAuthSession *active = pending;
        if (active) [self finishAuth:active error:@"Steam 登录已超时，请重新登录。"];
    });
    return auth;
}

- (void)finishAuth:(PSSteamAuthSession *)auth error:(NSString *)error
{
    if (!auth || _auth != auth) return;
    _auth = nil;
    [auth.network invalidateAndCancel];
    PSAuthCompletion completion = auth.completion;
    PSGuardCompletion guardCompletion = auth.guardCompletion;
    auth.guardCompletion = nil;
    NSString *account = error ? nil : _accountName;
    dispatch_async(dispatch_get_main_queue(), ^{
        if (guardCompletion) guardCompletion(!error, error);
        completion(!error, account, error);
    });
}

- (void)cancelAuth
{
    if (!NSThread.isMainThread) {
        dispatch_async(dispatch_get_main_queue(), ^{ [self cancelAuth]; });
        return;
    }
    [self finishAuth:_auth error:@"已取消 Steam 登录。"];
}

- (void)publishChallenge:(NSString *)challenge auth:(PSSteamAuthSession *)auth
{
    if (!challenge.length || !auth.challenge) return;
    NSURL *url = [NSURL URLWithString:challenge];
    if (![url.scheme.lowercaseString isEqualToString:@"https"] ||
        !([url.host.lowercaseString isEqualToString:@"s.team"] ||
          PSHostUnder(url.host.lowercaseString, @"steampowered.com")) || url.user || url.password) {
        [self finishAuth:auth error:@"Steam 返回了无效的登录二维码。"];
        return;
    }
    UIImage *image = PSRenderQR(challenge);
    dispatch_async(dispatch_get_main_queue(), ^{
        if (self->_auth == auth) auth.challenge(challenge, image, @"请使用手机 Steam App 扫码确认登录");
    });
}

- (void)pollAuth:(PSSteamAuthSession *)auth delay:(NSTimeInterval)delay
{
    if (_auth != auth || auth.polling) return;
    auth.polling = YES;
    __weak PSSteamAuthSession *pending = auth;
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(delay * NSEC_PER_SEC)), dispatch_get_main_queue(), ^{
        PSSteamAuthSession *active = pending;
        if (!active || self->_auth != active) return;
        if (UIApplication.sharedApplication.applicationState != UIApplicationStateActive) {
            active.polling = NO;
            active.waitingForForeground = YES;
            return;
        }
        NSMutableData *request = [NSMutableData data];
        PBWriteVarint(request, 1, active.clientID);
        PBWriteBytes(request, 2, active.requestID);
        PSAuthCall(active, @"PollAuthSessionStatus", request, YES, ^(PSFields *fields, NSString *error) {
            if (self->_auth != active) return;
            active.polling = NO;
            if (error) {
                if ([error isEqualToString:PSNetworkError]) {
                    if (UIApplication.sharedApplication.applicationState != UIApplicationStateActive) {
                        active.waitingForForeground = YES;
                        return;
                    }
                    active.transientFailures += 1;
                    if (active.transientFailures <= 6) {
                        [self pollAuth:active delay:1.5];
                        return;
                    }
                }
                [self finishAuth:active error:error];
                return;
            }
            active.transientFailures = 0;
            uint64_t changed = PBNumber(fields, 1);
            if (changed) active.clientID = changed;
            NSString *challenge = PBString(fields, 2);
            if (challenge.length) [self publishChallenge:challenge auth:active];
            if (self->_auth != active) return;
            NSString *token = PBString(fields, 3);
            if (!token.length) {
                [self pollAuth:active delay:active.interval];
                return;
            }
            NSString *account = PBString(fields, 6);
            if (!account.length) account = active.account;
            uint64_t tokenID = PSSteamIDFromToken(token);
            uint64_t steamID = active.steamID ?: tokenID;
            if (!steamID || !account.length || (active.steamID && tokenID && tokenID != active.steamID)) {
                [self finishAuth:active error:@"Steam 返回了不完整或不一致的登录会话。"];
                return;
            }
            if (!PSSaveSession(account, token, steamID)) {
                [self finishAuth:active error:@"无法将 Steam 登录会话保存到 iOS 钥匙串。"];
                return;
            }
            [self cancelDownload];
            self->_accountName = [account copy];
            self->_refreshToken = [token copy];
            self->_steamID64 = steamID;
            [self finishAuth:active error:NULL];
        });
    });
}

- (void)beginQRLoginWithChallengeHandler:(void (^)(NSString *, UIImage *, NSString *))challengeHandler
                              completion:(PSAuthCompletion)completion
{
    PSOnMain(^{
        PSSteamAuthSession *auth = [self startAuth:completion];
        if (!auth) return;
        auth.challenge = challengeHandler;
        NSMutableData *request = [NSMutableData data];
        // Authentication.BeginAuthSessionViaQR: name=1, platform=2, details=3, website=4.
        PBWriteString(request, 1, PSDeviceName);
        PBWriteVarint(request, 2, 1);
        PBWriteBytes(request, 3, PSDeviceDetails());
        PBWriteString(request, 4, @"Client");
        PSAuthCall(auth, @"BeginAuthSessionViaQR", request, YES, ^(PSFields *fields, NSString *error) {
            if (self->_auth != auth) return;
            auth.clientID = PBNumber(fields, 1);
            auth.requestID = PBData(fields, 3);
            auth.interval = PSPollInterval(fields, 4);
            NSString *challenge = PBString(fields, 2);
            if (error || !auth.clientID || !auth.requestID.length || !challenge.length) {
                [self finishAuth:auth error:error ?: @"Steam 返回了不完整的扫码登录会话。"];
                return;
            }
            [self publishChallenge:challenge auth:auth];
            [self pollAuth:auth delay:auth.interval];
        });
    });
}

- (void)beginPasswordLoginWithAccount:(NSString *)accountName
                             password:(NSString *)password
                         guardHandler:(void (^)(PSSteamGuardType, NSString *))guardHandler
                           completion:(PSAuthCompletion)completion
{
    NSString *account = [[accountName stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet] copy];
    NSString *passwordCopy = [password copy];
    PSOnMain(^{
        if (!account.length || !passwordCopy.length) {
            dispatch_async(dispatch_get_main_queue(), ^{ completion(NO, nil, @"请输入 Steam 账号和密码。"); });
            return;
        }
        PSSteamAuthSession *auth = [self startAuth:completion];
        if (!auth) return;
        auth.account = account;
        NSMutableData *keyRequest = [NSMutableData data];
        PBWriteString(keyRequest, 1, account);
        PSAuthCall(auth, @"GetPasswordRSAPublicKey", keyRequest, NO, ^(PSFields *keyFields, NSString *keyError) {
            if (self->_auth != auth) return;
            if (keyError) {
                [self finishAuth:auth error:keyError];
                return;
            }
            NSString *encrypted = PSEncryptPassword(passwordCopy, PBString(keyFields, 1), PBString(keyFields, 2));
            uint64_t timestamp = PBNumber(keyFields, 3);
            if (!encrypted.length || !timestamp) {
                [self finishAuth:auth error:@"无法使用 Steam 提供的 RSA 公钥加密密码。"];
                return;
            }
            NSMutableData *request = [NSMutableData data];
            PBWriteString(request, 1, PSDeviceName);
            PBWriteString(request, 2, account);
            PBWriteString(request, 3, encrypted);
            PBWriteVarint(request, 4, timestamp);
            PBWriteVarint(request, 5, 1);
            PBWriteVarint(request, 6, 1);
            PBWriteVarint(request, 7, 1);
            PBWriteString(request, 8, @"Client");
            PBWriteBytes(request, 9, PSDeviceDetails());
            PSAuthCall(auth, @"BeginAuthSessionViaCredentials", request, YES, ^(PSFields *fields, NSString *error) {
                if (self->_auth != auth) return;
                auth.clientID = PBNumber(fields, 1);
                auth.requestID = PBData(fields, 2);
                auth.interval = PSPollInterval(fields, 3);
                auth.steamID = PBNumber(fields, 5);
                if (error || !auth.clientID || !auth.requestID.length) {
                    [self finishAuth:auth error:error ?: @"Steam 返回了不完整的密码登录会话。"];
                    return;
                }
                NSMutableDictionary<NSNumber *, NSString *> *allowed = [NSMutableDictionary dictionary];
                for (id value in fields[@4]) {
                    if (![value isKindOfClass:NSData.class]) continue;
                    PSFields *confirmation = PBReadFields(value);
                    uint64_t type = PBNumber(confirmation, 1);
                    if (type >= PSSteamGuardTypeNone && type <= PSSteamGuardTypeDeviceConfirmation)
                        allowed[@(type)] = PBString(confirmation, 2) ?: @"";
                }
                BOOL approve = allowed[@(PSSteamGuardTypeDeviceConfirmation)] != nil;
                BOOL noGuard = allowed[@(PSSteamGuardTypeNone)] != nil;
                NSString *prompt = nil;
                if (noGuard || ![fields[@4] count]) {
                    [self pollAuth:auth delay:0];
                    return;
                }
                if (allowed[@(PSSteamGuardTypeDeviceCode)]) {
                    auth.guardType = PSSteamGuardTypeDeviceCode;
                    prompt = @"请输入 Steam App 中的 5 位验证码。";
                } else if (allowed[@(PSSteamGuardTypeEmailCode)]) {
                    auth.guardType = PSSteamGuardTypeEmailCode;
                    NSString *hint = allowed[@(PSSteamGuardTypeEmailCode)];
                    prompt = hint.length ? [NSString stringWithFormat:@"请输入发送到 %@ 的 5 位验证码。", hint]
                                         : @"请输入 Steam 发送到电子邮箱的 5 位验证码。";
                } else if (approve) {
                    auth.guardType = PSSteamGuardTypeDeviceConfirmation;
                    prompt = @"请在手机 Steam App 中批准登录。";
                } else {
                    [self finishAuth:auth error:@"Steam 要求当前启动器无法完成的验证方式，请尝试扫码登录。"];
                    return;
                }
                if (approve) {
                    if (auth.guardType != PSSteamGuardTypeDeviceConfirmation)
                        prompt = [prompt stringByAppendingString:@"也可以在手机 Steam App 中批准登录。"];
                    [self pollAuth:auth delay:0];
                }
                if (guardHandler) guardHandler(auth.guardType, prompt);
            });
        });
    });
}

- (void)submitSteamGuardCode:(NSString *)code completion:(PSGuardCompletion)completion
{
    NSString *clean = [code stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet].uppercaseString;
    dispatch_async(dispatch_get_main_queue(), ^{
        PSSteamAuthSession *auth = self->_auth;
        if (!auth.steamID || (auth.guardType != PSSteamGuardTypeDeviceCode && auth.guardType != PSSteamGuardTypeEmailCode)) {
            completion(NO, @"当前没有等待验证码的 Steam 登录会话。");
            return;
        }
        if (auth.guardCompletion) {
            completion(NO, @"正在验证上一条 Steam Guard 验证码。");
            return;
        }
        NSCharacterSet *invalid = [[NSCharacterSet characterSetWithCharactersInString:@"ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789"] invertedSet];
        if (clean.length != 5 || [clean rangeOfCharacterFromSet:invalid].location != NSNotFound) {
            completion(NO, @"请输入 5 位 Steam Guard 验证码。");
            return;
        }
        auth.guardCompletion = completion;
        NSMutableData *request = [NSMutableData data];
        PBWriteVarint(request, 1, auth.clientID);
        PBWriteFixed64(request, 2, auth.steamID);
        PBWriteString(request, 3, clean);
        PBWriteVarint(request, 4, auth.guardType);
        PSAuthCall(auth, @"UpdateAuthSessionWithSteamGuardCode", request, YES, ^(PSFields *fields, NSString *error) {
            if (self->_auth != auth) return;
            auth.guardCompletion = nil;
            if (!error) [self pollAuth:auth delay:0];
            completion(!error, error);
        });
    });
}

- (void)downloadWorkshopItem:(NSString *)publishedFileId
               expectedModId:(NSString *)expectedModId
             toModsDirectory:(NSURL *)modsDirectory
                    progress:(PSProgress)progress
                  completion:(PSAuthCompletion)completion
{
    uint64_t published = PSDecimalID(publishedFileId);
    NSString *expected = [expectedModId copy];
    PSOnMain(^{
        if (!self.hasAcceptedDisclaimer || !self.isLoggedIn || self->_download || !published || !modsDirectory.isFileURL) {
            NSString *error = !self.hasAcceptedDisclaimer ? @"请先接受 Steam 登录免责声明。" :
                              !self.isLoggedIn ? @"请先登录 Steam，再下载创意工坊内容。" :
                              self->_download ? @"已有创意工坊模组正在下载。" : @"创意工坊条目编号或 Mods 目录无效。";
            dispatch_async(dispatch_get_main_queue(), ^{ completion(NO, nil, error); });
            return;
        }
        PSSteamDownload *operation = [PSSteamDownload new];
        operation.network = PSNetworkSession(6);
        operation.progress = progress;
        operation.completion = completion;
        self->_download = operation;
        NSString *account = self->_accountName;
        NSString *token = self->_refreshToken;
        uint64_t steamID = self->_steamID64;
        NSString *itemID = PSIDString(published);
        PSReport(operation, 0.05f, @"正在获取创意工坊条目信息…");
        dispatch_async(dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{
            NSFileManager *manager = NSFileManager.defaultManager;
            NSString *folder = [@".ps-workshop-" stringByAppendingString:NSUUID.UUID.UUIDString];
            NSURL *staging = [modsDirectory URLByAppendingPathComponent:folder isDirectory:YES];
            NSString *error = nil;
            NSString *installed = nil;
            if (![manager createDirectoryAtURL:staging withIntermediateDirectories:YES attributes:nil error:NULL]) {
                error = @"无法创建创意工坊模组暂存目录。";
            } else {
                if (PSStageWorkshop(operation, account, token, steamID, itemID, staging, &error)) {
                    PSReport(operation, 0.95f, @"正在安装创意工坊模组…");
                    installed = PSInstallStaging(operation, staging, modsDirectory, expected, itemID, &error);
                }
                [manager removeItemAtURL:staging error:NULL];
            }
            [operation.network invalidateAndCancel];
            dispatch_async(dispatch_get_main_queue(), ^{
                if (self->_download == operation) self->_download = nil;
                if (installed && operation.progress) operation.progress(1.0f, @"创意工坊模组已安装。");
                NSString *message = operation.cancelled ? @"已取消创意工坊下载。" : error;
                operation.completion(installed != nil, installed, installed ? nil : (message ?: PSNetworkError));
            });
        });
    });
}

- (void)cancelDownload
{
    if (!NSThread.isMainThread) {
        dispatch_async(dispatch_get_main_queue(), ^{ [self cancelDownload]; });
        return;
    }
    PSSteamDownload *operation = _download;
    if (!operation) return;
    @synchronized (operation) {
        if (operation.installed || operation.cancelled) return;
        operation.cancelled = YES;
    }
    [operation.network invalidateAndCancel];
}
@end
