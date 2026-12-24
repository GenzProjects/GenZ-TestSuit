# Consent Crash Fix (iOS – Google UMP consent form)

## The problem

On iOS, the game crashed when Google's consent form (UMP) appeared on the splash/welcome screen and the user
closed it. It did **not** crash when the form appeared later, during gameplay.

### Cause

1. `UmpManager` (in `0 Splash.unity`) requested Google's form right after Apple's tracking (ATT) prompt, while the
   welcome screen was still showing.
2. `FirebaseManager` is one of `ConsentManager.analyticalObjects`. With `waitForConsentToLoadFirebase` on, it only
   starts after the user taps **Accept** on the welcome screen.
3. When the form was closed, `UmpManager.OnDismissForm()` called
   `FirebaseManager.Instance.SendFirebaseConsentDetail(...)`. On the welcome screen `FirebaseManager.Instance` was
   still **null**, so this threw a `NullReferenceException`.
4. `OnDismissForm` is called from Google's native iOS code. An exception thrown inside a native callback is not
   caught and logged like a normal Unity error. On iOS it **ends the app**.

During gameplay the user had already tapped Accept, so Firebase was running, `Instance` was not null, and nothing
threw.

### Other crash risks found in the same code

- `FirebaseManager.SendFirebaseConsentDetail()` used `consentdata.Add(...)`. `OnDismissForm` reloads the form, so
  the second time consent was sent, `Add` threw "same key already added".
- `purposeConsents[9]` threw if the consent string was shorter than 10 characters.
- `purposeConsentsDefault[i]` (11 slots) overflowed if the consent string was longer than 11 characters.

---

## Changes

### 1. `Assets/AdsScripts-GenzAds/UmpManager.cs`

| Function | Change |
|---|---|
| `Start()` / `StartAfterTrackingPrompt()` | Still wait for Apple's tracking prompt first. They now call `StartAfterWelcomeConsent()` instead of `RequestConsentInfo()` directly. |
| `StartAfterWelcomeConsent()` (**new**) | If `ConsentManager` is in the scene and Accept hasn't been tapped yet, it waits for the `ConsentManager.ConsentAccepted` event. Otherwise (for example, a player who accepted in an earlier session) it requests the form right away. |
| `OnWelcomeConsentAccepted()` (**new**) | Runs when Accept is tapped and calls `RequestConsentInfo()`. |
| `StopWaitingForWelcomeConsent()` / `OnDestroy()` (**new**) | Unsubscribe from the event so nothing is called on an unloaded scene. |
| `OnDismissForm()` | Body wrapped in `try/catch`, so no exception can get back into Google's native code. Now calls `FirebaseManager.SaveConsentDetail(...)` (safe when Firebase is null) instead of `FirebaseManager.Instance.SendFirebaseConsentDetail(...)`. The consent string is copied with a length check and read from the padded 11-slot copy, so it can't go out of range. If the string doesn't match "personalized", the value is `'0'` (previously left blank, which Firebase also treated as denied). |

### 2. `Assets/AdsScripts-GenzAds/FirebaseManager.cs`

| Function | Change |
|---|---|
| `SaveConsentDetail(char)` (**new, static**) | Saves the choice in PlayerPrefs (`FirebasePendingConsent`). Sends it now if Firebase is ready, otherwise it waits. Safe to call before `FirebaseManager` exists. |
| `ApplyPendingConsent()` (**new**) | Sends the saved choice once Firebase is initialized, then deletes the saved value. |
| `InitializeFirebase()` | Calls `ApplyPendingConsent()` right after `_firebaseInitialized = true`. |
| `SendFirebaseConsentDetail(char)` | `consentdata.Add(key, value)` replaced with `consentdata[key] = value` (no duplicate-key exception). Wrapped in `try/catch`. |

### 3. `Assets/AdsScripts-GenzAds/ConsentManager.cs`

| Member | Change |
|---|---|
| `ConsentKey` | Now `public`. |
| `ConsentGiven` | Now `public static`, so `UmpManager` can check it. |
| `ConsentAccepted` (**new event**) | `public static event System.Action`, which `UmpManager` waits for. |
| `OnClickAcceptConsent()` | Fires `ConsentAccepted` when Accept is tapped, before `AfterConsent()` starts. |

### Behaviour change

On **both iOS and Android**, Google's consent form now appears right after the user taps **Accept** on the welcome
screen, instead of over the welcome screen.

---

## Android notes

- **When Firebase starts first** (`waitForConsentToLoadFirebase` off): this works.
  `FirebaseManager.SaveConsentDetail()` sends the choice right away if Firebase is running, sends it when
  `InitializeFirebase()` finishes if Firebase is still starting, and keeps it saved for a later launch if Firebase
  failed to start.
- **The scene may change while the form is loading.** The form then appears over gameplay. That's fine: the callbacks
  don't use anything destroyed with the scene.
- **Known gap (not fixed, by decision):** Google's consent callbacks are moved to Unity's main thread only when
  `MobileAds.RaiseAdEventsOnUnityMainThread = true` has been set. In this project that is set only in `AdMob.Start()`.
  On Android, the callbacks otherwise arrive on another thread, where `PlayerPrefs` calls fail. Because of the
  `try/catch` this **does not crash**, but that player's consent choice is not sent to Firebase. It can happen when
  `waitForFirebaseForAdLoading` is on, or when the player has `AdsStop` set (`AdMob.Start()` returns before setting
  the flag). The possible fix (adding `MobileAds.RaiseAdEventsOnUnityMainThread = true;` in
  `UmpManager.RequestConsentInfo()` before `ConsentInformation.Update(...)`) was **not applied, by choice**.

---

## How to test on iPhone

1. Delete the app so the first-launch flow runs again.
2. Turn on `isTestMode` on `UmpManager` in `0 Splash.unity` (fakes being in Europe so the form shows).
3. Allow tracking, tap **Accept**, then close Google's form. It should not crash.
4. In the Xcode log, look for `UMP form dismissed`. `OnDismissForm failed` should not appear.

Turn `isTestMode` **off** again before the release build.
