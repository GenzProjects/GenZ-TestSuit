// GenzMonetization-v1.4.2
using UnityEngine;
using GoogleMobileAds.Api;
using GoogleMobileAds.Ump.Api;
using System.Collections;
using System.Collections.Generic;

public class UmpManager : MonoBehaviour
{
    public bool isTestMode;
    public void Start()
    {
#if UNITY_IOS
        // iOS: Apple's tracking prompt comes first (ConsentManager). Google's consent form only shows when tracking is allowed.
        if (ConsentManager.AttPending) { StartCoroutine(StartAfterTrackingPrompt()); return; }
        if (!TrackingAllowsUmp()) return;
#endif
        StartAfterWelcomeConsent();
    }

#if UNITY_IOS
    IEnumerator StartAfterTrackingPrompt()
    {
        while (ConsentManager.AttPending) yield return null;
        if (TrackingAllowsUmp()) StartAfterWelcomeConsent();
    }

    // PlayerPrefs "UMP": 1 = tracking allowed, 0 = not. Not saved (a game without ConsentManager) = UMP as usual.
    static bool TrackingAllowsUmp()
    {
        if (!PlayerPrefs.HasKey(ConsentManager.AttKey) || PlayerPrefs.GetInt(ConsentManager.AttKey) == 1) return true;
        GenZLog.Info("UMP", "init", "skipped: iOS tracking (ATT) not allowed");
        return false;
    }
#endif

    bool waitingForWelcomeConsent;

    // Google's form waits until the user tapped Accept on the welcome screen (ConsentManager), so it never covers that
    // screen and Firebase (started on Accept) is already starting when the form is closed.
    void StartAfterWelcomeConsent()
    {
        if (FindObjectOfType<ConsentManager>() != null && !ConsentManager.ConsentGiven)
        {
            waitingForWelcomeConsent = true;
            ConsentManager.ConsentAccepted += OnWelcomeConsentAccepted;
            return;
        }
        RequestConsentInfo();
    }

    void OnWelcomeConsentAccepted()
    {
        StopWaitingForWelcomeConsent();
        RequestConsentInfo();
    }

    void StopWaitingForWelcomeConsent()
    {
        if (!waitingForWelcomeConsent) return;
        waitingForWelcomeConsent = false;
        ConsentManager.ConsentAccepted -= OnWelcomeConsentAccepted;
    }

    void OnDestroy()
    {
        StopWaitingForWelcomeConsent();
    }

    void RequestConsentInfo()
    {
        var debugSettings = new ConsentDebugSettings
        {
            // Geography appears as in EEA for debug devices.
            DebugGeography = DebugGeography.EEA,
            TestDeviceHashedIds = new List<string>
        {
            ""
        }
        };

        // Set tag for under age of consent.
        // Here false means users are not under age.
        ConsentRequestParameters request = new ConsentRequestParameters
        {
            TagForUnderAgeOfConsent = false,
            ConsentDebugSettings = debugSettings,
        };

        if (isTestMode)
            request.ConsentDebugSettings.TestDeviceHashedIds.Add("3021088FF8D5A32DC449A6D54751B332");

        // Check the current consent information status.
        ConsentInformation.Update(request, OnConsentInfoUpdated);
    }
    void OnConsentInfoUpdated(FormError error)
    {
        if (error != null)
        {
            // Handle the error.
            //  UnityEngine.Debug.LogError("Form>> info Updated error "+error.Message);
            GenZLog.Fail("UMP", "init", "consent info update failed: " + error.ErrorCode + " " + error.Message);
            return;
        }
        GenZLog.Ok("UMP", "init", "status=" + ConsentInformation.ConsentStatus + " form=" + ConsentInformation.IsConsentFormAvailable());

        // If the error is null, the consent information state was updated.
        // You are now ready to check if a form is available.
        if (ConsentInformation.IsConsentFormAvailable())
        {
            LoadForm();
        }
    }
    public void Restart()
    {
        PlayerPrefs.DeleteAll();
        Application.LoadLevel(Application.loadedLevel);
    }
    private ConsentForm _consentForm;

    void LoadForm()
    {
        // Loads a consent form.
        ConsentForm.Load(OnLoadConsentForm);
    }

    void OnLoadConsentForm(ConsentForm consentForm, FormError error)
    {
        if (error != null)
        {
            // Handle the error.
            // UnityEngine.Debug.LogError("Form Load Error "+error.Message);
            GenZLog.Fail("UMP", "form", "load failed: " + error.ErrorCode + " " + error.Message);
            return;
        }
        // The consent form was loaded.
        // Save the consent form for future requests.
        _consentForm = consentForm;
        //  UnityEngine.Debug.LogError("Form>> Form Loaded");
        // You are now ready to show the form.
        if (ConsentInformation.ConsentStatus == ConsentStatus.Required)
        {
            // Debug.LogError("Form>> Form Required Done");
            _consentForm.Show(OnDismissForm);
        }
    }
    char[] purposeConsentsDefault = new char[11];

    char ispersonlizd;
    // Called from Google's native iOS/Android code. An exception thrown here is not caught by Unity: on iOS it ends
    // the app. So nothing in here may throw (everything is guarded and the body is wrapped in try/catch).
    void OnDismissForm(FormError error)
    {
        try
        {
            if (error != null)
            {
                GenZLog.Fail("UMP", "form", "show failed: " + error.ErrorCode + " " + error.Message);
                return;
            }
            Debug.Log("OnDismissForm");
            GenZLog.Ok("UMP", "form", "dismissed, status=" + ConsentInformation.ConsentStatus);

            string purposeConsents = ApplicationPreferences.GetString("IABTCF_PurposeConsents");
            for (int i = 0; i < purposeConsentsDefault.Length; i++)
                purposeConsentsDefault[i] = '0';

            if (!string.IsNullOrEmpty(purposeConsents))
            {
                // Copy only what fits in the 11-slot array.
                for (int i = 0; i < purposeConsents.Length && i < purposeConsentsDefault.Length; i++)
                    purposeConsentsDefault[i] = purposeConsents[i];

                // Read from the padded copy: a consent string shorter than 10 characters reads as '0', not out of range.
                char[] p = purposeConsentsDefault;
                if (p[0] == '1' && p[1] == '1' && p[2] == '1' && p[3] == '1' && p[6] == '1' && p[8] == '1' && p[9] == '1')
                    ispersonlizd = '1'; // personalized
                else
                    ispersonlizd = '0'; // non-personalized / limited

                // Safe even when Firebase is not started yet: saved and applied once it is.
                FirebaseManager.SaveConsentDetail(ispersonlizd);
            }
        }
        catch (System.Exception e)
        {
            Debug.LogError("UMP OnDismissForm failed: " + e);
        }

        // Handle dismissal by reloading form.
        LoadForm();
    }
}