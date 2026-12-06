#pragma once
#import <Foundation/Foundation.h>
#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

NSString * _Nullable PSNexusInstallLocalArchive(NSURL *archiveURL, NSURL *modsDirectory,
                                                 NSString * _Nullable * _Nullable errorMessage);

API_AVAILABLE(ios(13.0))
@interface PSNexusWorkshopClient : NSObject

+ (instancetype)sharedClient;

@property(nonatomic, readonly) BOOL hasAPIKey;
@property(nonatomic, readonly) BOOL isPremium;
@property(nonatomic, copy, readonly, nullable) NSString *username;
@property(nonatomic) BOOL webTranslationEnabled;

- (void)saveAndValidateAPIKey:(NSString *)apiKey
                   completion:(void (^)(BOOL valid, BOOL isPremium, NSString * _Nullable username, NSString * _Nullable errorMessage))completion;
- (void)clearAPIKey;
- (void)clearWebCookiesWithCompletion:(void (^ _Nullable)(void))completion;

- (void)presentAccountLoginFrom:(UIViewController *)presenter
                     completion:(void (^ _Nullable)(void))completion;

- (void)downloadOrOpenMod:(NSString *)nexusModId
                  modName:(NSString * _Nullable)modName
            expectedModId:(NSString * _Nullable)expectedModId
                     from:(UIViewController *)presenter
          toModsDirectory:(NSURL *)modsDirectory
               completion:(void (^ _Nullable)(BOOL installed, NSString * _Nullable installedModId, NSString * _Nullable message))completion;

@end

NS_ASSUME_NONNULL_END
