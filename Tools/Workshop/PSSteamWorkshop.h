#pragma once
#import <Foundation/Foundation.h>
#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

typedef NS_ENUM(NSInteger, PSSteamGuardType) {
    PSSteamGuardTypeNone = 1,
    PSSteamGuardTypeEmailCode = 2,
    PSSteamGuardTypeDeviceCode = 3,
    PSSteamGuardTypeDeviceConfirmation = 4,
};

API_AVAILABLE(ios(13.0))
@interface PSSteamWorkshopClient : NSObject

+ (instancetype)sharedClient;

@property(nonatomic, readonly) BOOL hasAcceptedDisclaimer;
@property(nonatomic, readonly) BOOL isLoggedIn;
@property(nonatomic, copy, readonly, nullable) NSString *accountName;
@property(nonatomic, readonly) uint64_t steamID64;
@property(nonatomic, readonly) BOOL isDownloading;

- (void)setDisclaimerAccepted:(BOOL)accepted;
- (void)logout;

- (void)beginQRLoginWithChallengeHandler:(void (^)(NSString *challengeURL, UIImage * _Nullable qrImage, NSString *statusText))challengeHandler
                              completion:(void (^)(BOOL success, NSString * _Nullable accountName, NSString * _Nullable errorMessage))completion;

- (void)beginPasswordLoginWithAccount:(NSString *)accountName
                             password:(NSString *)password
                         guardHandler:(void (^)(PSSteamGuardType guardType, NSString *promptMessage))guardHandler
                           completion:(void (^)(BOOL success, NSString * _Nullable accountName, NSString * _Nullable errorMessage))completion;

- (void)submitSteamGuardCode:(NSString *)code
                    completion:(void (^)(BOOL accepted, NSString * _Nullable errorMessage))completion;

- (void)cancelAuth;

- (void)downloadWorkshopItem:(NSString *)publishedFileId
               expectedModId:(NSString * _Nullable)expectedModId
             toModsDirectory:(NSURL *)modsDirectory
                    progress:(void (^ _Nullable)(float fraction, NSString *statusText))progress
                  completion:(void (^)(BOOL success, NSString * _Nullable installedModId, NSString * _Nullable errorMessage))completion;

- (void)cancelDownload;

@end

NS_ASSUME_NONNULL_END
