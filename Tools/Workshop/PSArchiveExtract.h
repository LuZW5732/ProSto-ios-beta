#pragma once
#import <Foundation/Foundation.h>

NS_ASSUME_NONNULL_BEGIN

BOOL PSExtract7zFileToDirectory(NSURL *archiveURL, NSURL *destinationDir,
                                NSString * _Nullable * _Nullable errorMessage);
BOOL PSExtractRarFileToDirectory(NSURL *archiveURL, NSURL *destinationDir,
                                 NSString * _Nullable * _Nullable errorMessage);

NS_ASSUME_NONNULL_END
