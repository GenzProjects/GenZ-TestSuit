#import <UIKit/UIKit.h>

// Records whether the app really went to the background (home / app switch).
// System popups (notification or tracking permission, App Store purchase sheet, Control Center)
// only make the app inactive and never post UIApplicationDidEnterBackgroundNotification.

static BOOL _wentToBackground = NO;

@interface AppBackgroundTracker : NSObject
@end

@implementation AppBackgroundTracker
+ (void)load
{
    [[NSNotificationCenter defaultCenter] addObserverForName:UIApplicationDidEnterBackgroundNotification
                                                      object:nil
                                                       queue:[NSOperationQueue mainQueue]
                                                  usingBlock:^(NSNotification *note) { _wentToBackground = YES; }];
}
@end

extern "C" bool _AppBackgroundTracker_ConsumeWentToBackground()
{
    BOOL value = _wentToBackground;
    _wentToBackground = NO;
    return value;
}
