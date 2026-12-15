// GenzMonetization-v1.4.1
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

// iOS: brings game audio back after a full-screen ad. Call Snapshot() just before an ad
// shows and ResetAudio() when it closes or fails to show (never on ad load events).
// Creates its own hidden DontDestroyOnLoad object at startup, so no scene setup is needed.
// On other platforms both calls are empty, and a copy left in a scene does nothing.
public class AudioSourceStatePreserver : MonoBehaviour
{
#if UNITY_IOS
    private struct AudioState
    {
        public AudioSource source;
        public float savedTime;
    }

    private static AudioSourceStatePreserver _instance;
    private static readonly List<AudioState> _showSnapshot = new List<AudioState>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Bootstrap()
    {
        EnsureInstance();
    }

    private static void EnsureInstance()
    {
        if (_instance != null) return;
        GameObject go = new GameObject("AudioSourceStatePreserver");
        go.hideFlags = HideFlags.HideInHierarchy;
        _instance = go.AddComponent<AudioSourceStatePreserver>();
    }

    void Awake()
    {
        if (_instance != null && _instance != this)
        {
            Destroy(this); // a scene copy: the startup host already does the work
            return;
        }
        _instance = this;
        DontDestroyOnLoad(gameObject);
    }

    void OnDestroy()
    {
        if (_instance == this) _instance = null;
    }

    // Takes the playing sources now (call just before an ad is shown).
    public static void Snapshot()
    {
        _showSnapshot.Clear();
        AddPlaying(_showSnapshot);
    }

    // Restarts Unity audio and resumes what was playing before the ad or before this call.
    public static void ResetAudio()
    {
        List<AudioState> states = new List<AudioState>();
        AddPlaying(states);

        // Add sources that were playing when the ad was shown but are no longer reported as playing.
        foreach (AudioState s in _showSnapshot)
        {
            if (s.source == null) continue;
            bool known = false;
            foreach (AudioState t in states)
            {
                if (t.source == s.source) { known = true; break; }
            }
            if (!known) states.Add(s);
        }
        _showSnapshot.Clear();

        AudioSettings.Reset(AudioSettings.GetConfiguration());

        Restore(states, false);

        EnsureInstance();
        if (_instance != null) _instance.StartCoroutine(RestoreNextFrame(states));
    }

    private static IEnumerator RestoreNextFrame(List<AudioState> states)
    {
        yield return null;
        Restore(states, true);
    }

    private static void AddPlaying(List<AudioState> list)
    {
        AudioSource[] sources = FindObjectsByType<AudioSource>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        if (sources == null) return;

        foreach (AudioSource source in sources)
        {
            if (source == null || !source.isPlaying) continue;
            list.Add(new AudioState { source = source, savedTime = source.time });
        }
    }

    // Plays every source again. Never stops anything.
    private static void Restore(List<AudioState> states, bool onlyIfSilent)
    {
        foreach (AudioState state in states)
        {
            AudioSource source = state.source;
            if (source == null) continue; // destroyed (e.g. scene change)
            if (!source.isActiveAndEnabled) continue;
            if (onlyIfSilent && source.isPlaying) continue;

            if (source.clip != null && state.savedTime < source.clip.length)
            {
                source.time = state.savedTime;
            }

            source.Play();
        }
    }
#else
    public static void Snapshot() { }
    public static void ResetAudio() { }
#endif
}
