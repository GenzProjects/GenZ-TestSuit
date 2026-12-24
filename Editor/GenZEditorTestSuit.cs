// GenZ-TestSuit-v1.4.2
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace GenZ.TestSuit
{
    /// <summary>
    /// "GenZ-EditorTestSuit": verifies SDK setup in the SDK scene and the SDK settings assets,
    /// optionally against the studio's Google Sheet. Works without compile-time references to the
    /// SDK/ad scripts: components and assets are matched by class name and fields are read via SerializedObject.
    /// </summary>
    public static class GenZEditorTestSuit
    {
        public const string SuiteName = "GenZ-EditorTestSuit";
        const string GoogleTestPublisher = "ca-app-pub-3940256099942544";
        static readonly Regex AdMobUnitRegex = new Regex(@"^ca-app-pub-\d{16}/\d{10}$");
        static readonly Regex AdMobAppRegex = new Regex(@"^ca-app-pub-\d{16}~\d{10}$");
        static readonly Regex MaxUnitRegex = new Regex(@"^[0-9a-fA-F]{16}$");
        static readonly Regex MaxSdkKeyRegex = new Regex(@"^[A-Za-z0-9_-]{86}$");
        static readonly Regex AdjustTokenRegex = new Regex(@"^[a-z0-9]{12}$");
        static readonly Regex GaGameKeyRegex = new Regex(@"^[0-9a-f]{32}$");
        static readonly Regex GaSecretKeyRegex = new Regex(@"^[0-9a-f]{40}$");
        static readonly Regex AppMetricaKeyRegex = new Regex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$");
        static readonly Regex PlayProductRegex = new Regex(@"^[a-z0-9][a-z0-9._]*$");
        static readonly Regex AdsNameRegex = new Regex(@"^(ads?|ad[s]?[ _-]?(manager|object|obj|holder|sdk|controller)s?)$", RegexOptions.IgnoreCase);

        /// <summary>Path of the scene used by the last run (for "Open SDK scene").</summary>
        public static string LastScenePath { get; private set; }
        /// <summary>Hierarchy path of the Ads object found by the last run.</summary>
        public static string LastAdsObjectPath { get; private set; }

        /// <summary>State shared by all checks of one run.</summary>
        class RunContext
        {
            public GenZSheetReader sheet;
            public readonly Dictionary<string, string> idOwners = new Dictionary<string, string>(); // id value -> first "Rule › Field"
            public readonly Dictionary<string, string> values = new Dictionary<string, string>();   // "Rule/Field" -> value (for sameAs)
            public readonly List<IdFix> fixes = new List<IdFix>();                                   // IDs Auto Apply can set from the sheet
            public HashSet<GameObject> startedByConsent = new HashSet<GameObject>();               // inactive SDK objects ConsentManager switches on
            public bool v133;                                                                        // the project uses GenZ Ads v1.33 or newer
        }

        /// <param name="package">The game whose sheet row the project is checked against (picked in the window). Null = this project's package.</param>
        /// <param name="pickedAsThisProject">The picked game was marked "This project" in the window: a package different from Player Settings is Info, not a warning.</param>
        public static TestReport Run(GenZTestSuitConfig cfg, string package = null, bool pickedAsThisProject = false)
        {
            var report = new TestReport(SuiteName);
            var env = report.Section("Environment", TestStage.Ids);
            var ctx = new RunContext();
            LastScenePath = null;
            LastAdsObjectPath = null;

            var projectPkg = GenZTestSuitConfig.PackageName;
            var pkg = string.IsNullOrEmpty(package) ? projectPkg : package;
            if (pkg == projectPkg)
                env.Add("Package name", string.IsNullOrEmpty(pkg) ? CheckStatus.Fail : CheckStatus.Info, pkg,
                    string.IsNullOrEmpty(pkg) ? "Package name is empty in Player Settings" : "From Build Settings platform: " + EditorUserBuildSettings.activeBuildTarget);
            else if (pickedAsThisProject)
                env.Add("Package name", CheckStatus.Info, pkg,
                    $"Picked in the Game list as this project's game; its sheet row is used. Player Settings ({EditorUserBuildSettings.activeBuildTarget}) say {projectPkg}.");
            else
                env.Add("Package name", CheckStatus.Warn, pkg,
                    $"Picked in the Game list. Player Settings say {projectPkg}: the build would ship with that package unless you change it.");

            // 1. Google Sheet (optional) — download first so a bad link is reported even if the scene check fails.
            if (cfg.verifyAgainstSheet)
            {
                var url = cfg.EffectiveSheetUrl;
                var sheet = new GenZSheetReader();
                if (!sheet.Download(url, cfg.SheetTabsFor(GenZTestSuitConfig.IosTarget)) || !sheet.SelectGame(pkg, cfg.packageColumnNames))
                    env.Add("Google Sheet", CheckStatus.Fail, Shorten(url, 60), sheet.error);
                else
                {
                    ctx.sheet = sheet;
                    env.Add("Google Sheet", CheckStatus.Pass, pkg, "Row found"
                        + (sheet.tabsUsed.Count > 0 ? $" · tabs: {string.Join(", ", sheet.tabsUsed)}" : "")
                        + $" · columns: {string.Join(", ", sheet.headers)}");
                }
            }
            else
                env.Add("Google Sheet", CheckStatus.Info, "", "Sheet verification turned off");

            // The GenZ Ads version the project uses: v1.33 features are required from v1.33 projects, only reported for v1.32.
            var adsPkg = GenZCodeChecks.DetectAdsVersion();
            env.Add("GenZ Ads package", CheckStatus.Info, adsPkg.Label + (adsPkg.folder != null ? " · " + adsPkg.folder : ""),
                $"Checked as {adsPkg.Label}, from {adsPkg.how}" + (adsPkg.V133 ? "" : ". Features added in " + GenZTestSuitInfo.AdsV + " are only reported"));

            if (EditorUtility.scriptCompilationFailed)
                env.Add("Script compilation", CheckStatus.Fail, "", "The project has compile errors — fix them first (Console). Scene scripts show as Missing until then.")
                    .stage = TestStage.Integration;

            // 2. Scenes + Ads object, then every rule. Scenes opened here stay open until all checks are done.
            var opened = new List<Scene>();
            var taichi = cfg.taichi ?? new TaichiSettings();
            var taichiIn = new TaichiInput();
            bool ios = EditorUserBuildSettings.activeBuildTarget == BuildTarget.iOS;
            var codeSettings = cfg.codeChecks ?? new CodeCheckSettings();
            GenZSourceModel model = null; // the game's scripts, read once for the Taichi and code checks
            GenZSourceModel Model() => model ?? (model = GenZSourceModel.Load(codeSettings.excludeFolders ?? new string[0]));
            if (cfg.runIdChecks || taichi.enabled)
            try
            {
                var scenes = OpenCandidateScenes(cfg, env, opened);
                var ads = FindAdsObject(cfg, env, scenes);
                var sdkScene = ads != null ? ads.scene : scenes.FirstOrDefault();
                if (taichi.enabled) ReadTaichiSwitches(taichi, scenes, ads, taichiIn);
                // v1.33: SDK objects start inactive and ConsentManager switches them on (its Analytical / Monetization Objects).
                ctx.startedByConsent = ConsentStartedObjects(scenes);
                ctx.v133 = adsPkg.V133;

                if (cfg.runIdChecks)
                foreach (var rule in cfg.rules.Select(r => r.For(ios))) // iOS: iOS field names / platform, "Android" → "iOS" in labels
                {
                    switch (rule.target)
                    {
                        case RuleTarget.AdsObject: CheckAdsObjectRule(report, rule, ads, scenes, ctx); break;
                        case RuleTarget.SceneObject: CheckSceneObjectRule(report, rule, scenes, sdkScene, ctx); break;
                        case RuleTarget.Asset: CheckAssetRule(report, rule, ctx); break;
                    }
                }

                if (cfg.runIntegrationChecks)
                    CheckConsentManager(report.Section(SectionConsent, TestStage.Integration), scenes, opened, adsPkg.V133);

                if (cfg.runIntegrationChecks && ios)
                    CheckAttFirstScene(report.Section(SectionAttScene, TestStage.Integration), scenes, opened,
                        GenZCodeChecks.AttPromptClasses(Model()), GenZCodeChecks.StartsSdkAtLaunch(Model()));

                // Privacy policy and More Games links = the live store's links in the sheet. Scanned while the SDK scenes
                // (and the first build scene the consent check may have opened) are open, so their buttons get Auto Correct.
                if (cfg.runIdChecks && (cfg.storeLinks ?? new StoreLinkSettings()).enabled)
                    GenZStoreLinkChecks.Run(report, ctx.sheet, cfg, scenes.Concat(opened).Distinct().ToList(), ctx.fixes, ios, pkg);
            }
            finally
            {
                foreach (var s in opened)
                    if (s.IsValid() && s.isLoaded) EditorSceneManager.CloseScene(s, true);
            }

            // 3. SDK files and Android build setup (no scene needed).
            if (cfg.runIntegrationChecks)
            {
                GenZIntegrationChecks.Run(report, pkg, cfg.integration ?? new IntegrationSettings(), ios);
                var player = cfg.playerSettings ?? new AndroidPlayerRules();
                if (player.enabled && !ios) GenZPlayerSettingsChecks.Run(report, player);
                else if (player.enabled)
                    report.Section("Player Settings (Android)", TestStage.Integration).Add("Build target", CheckStatus.Info, "iOS",
                        "The build target is iOS: the Android Player Settings aren't checked (switch to Android in Build Settings to check them)");
                GenZDeepTestSuit.CheckRelease(report, cfg, ios);
                GenZSigning.Check(report, ctx.sheet, cfg.signing ?? new SigningSettings());
            }

            report.idFixes.AddRange(ctx.fixes);

            // 4. Taichi and the other code checks read the same scripts: load them once.
            if (taichi.enabled || codeSettings.enabled)
            {
                Model();
                if (taichi.enabled)
                {
                    if (ctx.sheet != null)
                    {
                        taichiIn.sheetRead = true;
                        taichiIn.sheetCount = ctx.sheet.Lookup(taichi.taichi2SheetColumns, out taichiIn.sheetColumn);
                    }
                    GenZCodeChecks.RunTaichi(report, codeSettings, taichi, taichiIn, model);

                    // Auto Apply can write the sheet's Taichi 2.0 count into the Inspector default or, for a game
                    // without one (no RemoteConfigManager), into the number written in code.
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    if (taichiIn.sheetCount != null
                        && int.TryParse(taichiIn.sheetCount.Trim(), System.Globalization.NumberStyles.Integer, inv, out var sheetImp))
                    {
                        var sheetText = sheetImp.ToString(inv);
                        if (taichiIn.taichi2DefaultProperty != null)
                        {
                            if (taichiIn.taichi2Default != sheetText)
                                report.idFixes.Add(new IdFix
                                {
                                    label = "Taichi 2.0 › default impressions",
                                    current = taichiIn.taichi2Default,
                                    expected = sheetText,
                                    propertyPath = taichiIn.taichi2DefaultProperty,
                                    scenePath = taichiIn.defaultFile,
                                    objectPath = taichiIn.defaultObjectPath,
                                    componentType = taichiIn.defaultComponent
                                });
                        }
                        else if (taichiIn.taichi2CodeFile != null)
                        {
                            var suffix = Regex.Match(taichiIn.taichi2CodeValue, @"[lLuUfFdDmM]+$").Value; // keep 50L a long
                            var number = taichiIn.taichi2CodeValue.Substring(0, taichiIn.taichi2CodeValue.Length - suffix.Length);
                            if (!double.TryParse(number, System.Globalization.NumberStyles.Float, inv, out var codeImp) || Math.Abs(codeImp - sheetImp) > 1e-9)
                                report.idFixes.Add(new IdFix
                                {
                                    label = "Taichi 2.0 › default impressions (code)",
                                    current = taichiIn.taichi2CodeValue,
                                    expected = sheetText + suffix,
                                    codeFile = taichiIn.taichi2CodeFile,
                                    codeLine = taichiIn.taichi2CodeLine,
                                    codeContext = taichiIn.taichi2CodeContext,
                                    codeValue = taichiIn.taichi2CodeValue
                                });
                        }
                    }
                }
                if (codeSettings.enabled)
                    GenZCodeChecks.Run(report, codeSettings, model, EditorUserBuildSettings.activeBuildTarget == BuildTarget.iOS);
            }
            return report;
        }

        /// <summary>Reads the Taichi 1.0 / 2.0 switches from the manager component (Ads object first, then any object in the SDK scenes).</summary>
        static void ReadTaichiSwitches(TaichiSettings t, List<Scene> scenes, GameObject ads, TaichiInput input)
        {
            ReadTaichiDefaults(t, scenes, ads, input);
            Component comp = ads != null ? FindComponent(ads, t.managerClasses) : null;
            if (comp == null)
                foreach (var scene in scenes)
                {
                    var go = AllObjects(scene).FirstOrDefault(o => FindComponent(o, t.managerClasses) != null);
                    if (go != null) { comp = FindComponent(go, t.managerClasses); break; }
                }
            if (comp == null)
            {
                input.note = $"No {string.Join(" / ", t.managerClasses)} in " + (scenes.Count == 0 ? "the SDK scene" : string.Join(", ", scenes.Select(s => s.name)));
                return;
            }

            input.sceneRead = true;
            input.where = comp.gameObject.scene.name + " › " + HierarchyPath(comp.transform) + " (" + comp.GetType().Name + ")";
            input.file = comp.gameObject.scene.path;
            var so = new SerializedObject(comp);
            var p1 = FindProperty(so, t.taichi1Flags);
            var p2 = FindProperty(so, t.taichi2Flags);
            if (p1 != null && p1.propertyType == SerializedPropertyType.Boolean) { input.taichi1 = p1.boolValue; input.taichi1Flag = p1.name; }
            if (p2 != null && p2.propertyType == SerializedPropertyType.Boolean) { input.taichi2 = p2.boolValue; input.taichi2Flag = p2.name; }
        }

        /// <summary>The Taichi defaults set in the Inspector (RemoteConfigManager: Ads object first, then any object in the SDK scenes).</summary>
        static void ReadTaichiDefaults(TaichiSettings t, List<Scene> scenes, GameObject ads, TaichiInput input)
        {
            var classes = t.defaultClasses ?? new string[0];
            Component comp = ads != null ? FindComponent(ads, classes) : null;
            if (comp == null)
                foreach (var scene in scenes)
                {
                    var go = AllObjects(scene).FirstOrDefault(o => FindComponent(o, classes) != null);
                    if (go != null) { comp = FindComponent(go, classes); break; }
                }
            if (comp == null) return;

            input.defaultWhere = comp.gameObject.scene.name + " › " + HierarchyPath(comp.transform) + " (" + comp.GetType().Name + ")";
            input.defaultFile = comp.gameObject.scene.path;
            input.defaultObjectPath = HierarchyPath(comp.transform);
            input.defaultComponent = comp.GetType().Name;
            var so = new SerializedObject(comp);
            var d1 = FindProperty(so, t.taichi1DefaultFields ?? new string[0]);
            var d2 = FindProperty(so, t.taichi2DefaultFields ?? new string[0]);
            if (d1 != null && (d1.propertyType == SerializedPropertyType.Float || d1.propertyType == SerializedPropertyType.Integer))
                input.taichi1Default = DisplayValue(d1);
            if (d2 != null && d2.propertyType == SerializedPropertyType.Integer)
            {
                input.taichi2Default = DisplayValue(d2);
                input.taichi2DefaultProperty = d2.propertyPath;
            }
        }

        // ---------------------------------------------------------------- consent screen (ConsentManager, GenZ Ads v1.33)

        const string SectionConsent = "Consent screen and startup (ConsentManager)";

        // The first scene's ConsentManager shows the consent screen, then starts the analytics and ad objects and loads the
        // next scene. Checked: it's in the first build scene, its screens and objects are set, ad objects start inactive (never
        // before consent), something fetches Remote Config, the next scene is valid (not itself), and every button in that
        // scene calls a method that exists (Accept included). A game without ConsentManager (v1.32) gets one Info row.
        static void CheckConsentManager(ReportSection sec, List<Scene> scenes, List<Scene> opened, bool v133)
        {
            var build = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToList();
            Component cm = FindConsentManager(scenes);
            if (cm == null && build.Count > 0)
            {
                // It belongs in the first build scene: open that one too if the SDK scene isn't it.
                var first = SceneManager.GetSceneByPath(build[0]);
                if (!(first.IsValid() && first.isLoaded) && System.IO.File.Exists(build[0]))
                {
                    first = EditorSceneManager.OpenScene(build[0], OpenSceneMode.Additive);
                    opened.Add(first);
                }
                if (first.IsValid()) cm = FindConsentManager(new List<Scene> { first });
            }
            if (cm == null)
            {
                bool script = AssetDatabase.FindAssets("ConsentManager t:MonoScript").Length > 0;
                // Required from a GenZ Ads v1.33 project; a v1.32 one has no ConsentManager.
                var status = v133 ? CheckStatus.Fail : script ? CheckStatus.Warn : CheckStatus.Info;
                sec.Add("ConsentManager", status, script ? "not in a scene" : v133 ? "missing" : "v1.32 package",
                    script ? $"The ConsentManager script exists but isn't in the first build scene ({(build.Count > 0 ? build[0] : "none")}) or the SDK scene: no consent screen, and nothing starts the ad objects"
                    : v133 ? "GenZ Ads " + GenZTestSuitInfo.AdsV + " starts the game from ConsentManager (consent screen, then the analytics and ad objects): copy it from the release and put it in the first scene"
                           : "No ConsentManager (GenZ Ads v1.32; it's new in " + GenZTestSuitInfo.AdsV + "): not checked");
                return;
            }

            var scene = cm.gameObject.scene;
            var so = new SerializedObject(cm);
            string where = HierarchyPath(cm.transform);
            int ownIndex = build.IndexOf(scene.path);
            sec.Add("In the first scene", ownIndex == 0 ? CheckStatus.Pass : CheckStatus.Warn, scene.name,
                ownIndex == 0 ? $"{where} is in the first build scene" : $"{where} is in {scene.path}, not the first build scene ({(build.Count > 0 ? build[0] : "none")}): the game starts before the consent screen and ad setup");

            // Screens.
            var consentScreen = so.FindProperty("_consentScreen");
            if (consentScreen != null)
                sec.Add("Consent screen assigned", consentScreen.objectReferenceValue != null ? CheckStatus.Pass : CheckStatus.Fail,
                    consentScreen.objectReferenceValue != null ? consentScreen.objectReferenceValue.name : "None",
                    consentScreen.objectReferenceValue != null ? "Shown in the first session" : "Empty: a new player gets no consent screen and can't accept, so the game never starts");
            var loadingScreen = so.FindProperty("_loadingScreen");
            if (loadingScreen != null && loadingScreen.objectReferenceValue == null)
                sec.Add("Loading screen assigned", CheckStatus.Warn, "None", "Empty: nothing is shown while the game waits for Remote Config");

            // Objects it starts.
            bool waitConsent = so.FindProperty("waitForConsentToLoadFirebase")?.boolValue ?? true;
            var analytics = ObjectList(so.FindProperty("analyticalObjects"));
            var ads = ObjectList(so.FindProperty("monetizationObjects"));
            if (ads.Count == 0)
                sec.Add("Monetization objects", CheckStatus.Fail, "none", "Monetization Objects is empty: no ad SDK starts (Ads, UnityIAP…)");
            for (int i = 0; i < ads.Count; i++)
            {
                var go = ads[i];
                if (go == null) { sec.Add($"Monetization object {i}", CheckStatus.Fail, "None", "Empty element: remove it or assign the object"); continue; }
                sec.Add($"Monetization · {go.name}", go.activeSelf ? CheckStatus.Fail : CheckStatus.Pass, go.activeSelf ? "active" : "inactive",
                    go.activeSelf ? "Active in the scene, so it starts before consent. Untick it: ConsentManager starts it after consent" : "Starts only after consent");
            }
            for (int i = 0; i < analytics.Count; i++)
            {
                var go = analytics[i];
                if (go == null) { sec.Add($"Analytics object {i}", CheckStatus.Fail, "None", "Empty element: remove it or assign the object"); continue; }
                if (waitConsent && go.activeSelf)
                    sec.Add($"Analytics · {go.name}", CheckStatus.Warn, "active",
                        "Active in the scene, so it starts before consent although Wait For Consent To Load Firebase is on. Untick it");
            }

            // Remote Config: something must fetch it, or the startup always waits the whole timeout.
            bool firebase = analytics.Any(g => g != null && g.GetComponentsInChildren<Component>(true).Any(c => c != null && c.GetType().Name == "FirebaseManager"))
                            || AllObjects(scene).Any(g => g.activeInHierarchy && g.GetComponents<Component>().Any(c => c != null && c.GetType().Name == "FirebaseManager"));
            sec.Add("Firebase fetches Remote Config", firebase ? CheckStatus.Pass : CheckStatus.Warn, firebase ? "FirebaseManager" : "not found",
                firebase ? "FirebaseManager is in Analytical Objects or active in the scene"
                         : "No FirebaseManager in Analytical Objects or active in this scene: nothing fetches Remote Config, so the startup always waits the full timeout");

            // Next scene. SceneManager.LoadScene(index) counts enabled build scenes only.
            var mode = so.FindProperty("loadTargetSceneBy") ?? so.FindProperty("loadTargetSceneByBuildIndex");
            bool byIndex = mode == null || (mode.propertyType == SerializedPropertyType.Boolean ? mode.boolValue : mode.intValue == 1);
            if (byIndex)
            {
                int idx = so.FindProperty("targetSceneBuildIndex")?.intValue ?? -1;
                string target = idx >= 0 && idx < build.Count ? build[idx] : null;
                if (target == null)
                    sec.Add("Next scene", CheckStatus.Fail, "index " + idx, $"No enabled scene at build index {idx} ({build.Count} enabled scenes): loading fails");
                else if (target == scene.path)
                    sec.Add("Next scene", CheckStatus.Fail, "index " + idx, $"Index {idx} is {scene.name} itself: the startup loads its own scene again, forever");
                else
                    sec.Add("Next scene", CheckStatus.Pass, "index " + idx, "Loads " + target);
            }
            else
            {
                var name = so.FindProperty("targetSceneName")?.stringValue ?? "";
                bool inBuild = build.Any(p => System.IO.Path.GetFileNameWithoutExtension(p) == name || p == name);
                bool self = name == scene.name || name == scene.path;
                sec.Add("Next scene", !inBuild || self ? CheckStatus.Fail : CheckStatus.Pass, name.Length > 0 ? name : "empty",
                    !inBuild ? $"\"{name}\" isn't an enabled scene in Build Settings: loading fails"
                    : self ? "That's this scene itself: the startup loads it again, forever" : "Loads " + name);
            }

            // Buttons (any UnityEvent in the scene): the Accept button calls OnClickAcceptConsent, and no call points at a
            // missing script or method (e.g. a button still calling a deleted Consent.OnClickPlay).
            bool accept = false;
            int brokenCalls = 0, hiddenCalls = 0;
            string acceptCovered = null;
            const System.Reflection.BindingFlags All = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
                                                       | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            foreach (var go in AllObjects(scene))
            foreach (var comp in go.GetComponents<Component>())
            {
                if (comp == null) continue;
                var it = new SerializedObject(comp).GetIterator();
                while (it.Next(true))
                {
                    if (it.name != "m_Calls" || !it.isArray) continue;
                    for (int k = 0; k < it.arraySize; k++)
                    {
                        var call = it.GetArrayElementAtIndex(k);
                        var target = call.FindPropertyRelative("m_Target")?.objectReferenceValue;
                        var method = call.FindPropertyRelative("m_MethodName")?.stringValue ?? "";
                        var typeName = call.FindPropertyRelative("m_TargetAssemblyTypeName")?.stringValue ?? "";
                        if (method.Length == 0) continue;
                        if (target == cm && method == "OnClickAcceptConsent")
                        {
                            var acceptCover = CoveredBy(go);
                            if (acceptCover == null) accept = true;
                            else acceptCovered = $"{HierarchyPath(go.transform)} is under {CoverName(acceptCover)}, which is drawn over its whole area and takes every tap";
                        }
                        bool exists = target != null && target.GetType() != typeof(MonoBehaviour)
                                      && target.GetType().GetMethods(All).Any(m => m.Name == method);
                        if (exists) continue;
                        var cls = typeName.Split(',')[0].Trim();
                        var cover = CoveredBy(go);
                        if (cover != null)
                        {
                            // e.g. an old PP button left under its replacement PP_Button: it can never be tapped.
                            hiddenCalls++;
                            sec.Add($"{HierarchyPath(go.transform)}: {(cls.Length > 0 ? cls + "." : "")}{method}", CheckStatus.Info, "hidden leftover",
                                $"Calls a {(target == null ? "missing target" : "missing method")}, but {CoverName(cover)} is drawn over its whole area, so it can never be tapped. "
                                + "A leftover copy: safe to delete");
                            continue;
                        }
                        brokenCalls++;
                        sec.Add($"{HierarchyPath(go.transform)}: {(cls.Length > 0 ? cls + "." : "")}{method}", CheckStatus.Fail, target == null ? "no target" : "missing method",
                            target == null ? "The event's target object or script is gone (deleted or Missing Script): tapping it does nothing. Point it at the right method"
                                           : $"{target.GetType().Name} has no method {method} (renamed or deleted): tapping it does nothing. Point it at the right method");
                    }
                }
            }
            sec.Add("Accept button", accept ? CheckStatus.Pass : CheckStatus.Fail, accept ? "OnClickAcceptConsent" : acceptCovered != null ? "covered" : "not wired",
                accept ? "A button the player can tap calls ConsentManager.OnClickAcceptConsent"
                       : acceptCovered != null ? acceptCovered + ": a new player can't accept, so the game never starts. Move it on top (later in the hierarchy) or untick Raycast Target on the cover"
                       : "No button in this scene calls ConsentManager.OnClickAcceptConsent: a new player can't accept, so the game never starts");
            if (brokenCalls == 0)
                sec.Add("Button / event calls", CheckStatus.Pass, scene.name, "Every button and event the player can tap calls a method that exists"
                    + (hiddenCalls > 0 ? $" ({hiddenCalls} hidden leftover{(hiddenCalls > 1 ? "s" : "")} listed as info)" : ""));
        }

        const string SectionAttScene = "iOS tracking prompt (ATT) first, before every SDK";

        // iOS: the script asking for tracking permission is active in the first build scene, and nothing active there starts an SDK by
        // itself (its Awake / Start would run before the player answers). The code side is GenZCodeChecks.CheckAttFirst.
        static void CheckAttFirstScene(ReportSection sec, List<Scene> scenes, List<Scene> opened, List<string> askers, List<string> starters)
        {
            var first = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).FirstOrDefault();
            if (first == null || !System.IO.File.Exists(first)) { sec.Add("First scene", CheckStatus.Fail, "none", "No enabled scene in Build Settings"); return; }
            if (askers.Count == 0) { sec.Add("Tracking prompt", CheckStatus.Info, "no script", "No script asks for Apple's tracking permission (see step 4, Startup order)"); return; }
            var scene = SceneManager.GetSceneByPath(first);
            if (!(scene.IsValid() && scene.isLoaded))
            {
                scene = EditorSceneManager.OpenScene(first, OpenSceneMode.Additive);
                opened.Add(scene);
            }

            bool Runs(Component c) => c != null && c.gameObject.activeInHierarchy && (!(c is Behaviour b) || b.enabled);
            var all = AllObjects(scene).SelectMany(g => g.GetComponents<Component>()).Where(c => c != null).ToList();
            var asker = all.Where(c => askers.Contains(c.GetType().Name)).OrderByDescending(Runs).FirstOrDefault();
            sec.Add("Tracking prompt in the first scene", asker != null && Runs(asker) ? CheckStatus.Pass : CheckStatus.Fail,
                asker != null ? asker.GetType().Name : "not found",
                asker == null ? $"{string.Join(" / ", askers)} asks for Apple's tracking permission but isn't in {first}, the first scene: the game and its SDKs start before the prompt"
                : Runs(asker) ? $"{HierarchyPath(asker.transform)} is active in {first}"
                : $"{HierarchyPath(asker.transform)} is inactive or disabled in {first}: the prompt isn't shown at launch");

            int early = 0;
            foreach (var c in all.Where(Runs))
            {
                var name = c.GetType().Name;
                if (askers.Contains(name)) continue;
                bool starts = starters.Contains(name) || name == "AppMetrica"
                              || name == "Adjust" && new SerializedObject(c).FindProperty("startManually")?.boolValue == false;
                if (!starts) continue;
                early++;
                sec.Add($"{HierarchyPath(c.transform)} ({name})", CheckStatus.Fail, "active at launch",
                    $"Active in the first scene, so {name} starts its SDK before the player answers Apple's tracking prompt. Untick the object and let the script that asks "
                    + "start it after the answer (GenZ Ads: ConsentManager's Analytical / Monetization Objects)");
            }
            if (early == 0)
                sec.Add("No SDK active before the prompt", CheckStatus.Pass, scene.name, "Nothing active in the first scene starts an SDK (ads, UMP, Firebase, Adjust, AppMetrica, GameAnalytics) by itself");
        }

        /// <summary>The objects every ConsentManager in these scenes switches on (its Analytical and Monetization Objects).</summary>
        static HashSet<GameObject> ConsentStartedObjects(IEnumerable<Scene> scenes)
        {
            var set = new HashSet<GameObject>();
            foreach (var cm in scenes.Where(s => s.IsValid() && s.isLoaded).SelectMany(AllObjects)
                         .SelectMany(g => g.GetComponents<Component>()).Where(c => c != null && c.GetType().Name == "ConsentManager"))
            {
                var so = new SerializedObject(cm);
                foreach (var name in new[] { "analyticalObjects", "monetizationObjects" })
                    foreach (var go in ObjectList(so.FindProperty(name)))
                        if (go != null) set.Add(go);
            }
            return set;
        }

        static Component FindConsentManager(IEnumerable<Scene> scenes) =>
            scenes.Where(s => s.IsValid() && s.isLoaded).SelectMany(AllObjects)
                .SelectMany(g => g.GetComponents<Component>()).FirstOrDefault(c => c != null && c.GetType().Name == "ConsentManager");

        static List<GameObject> ObjectList(SerializedProperty array)
        {
            var list = new List<GameObject>();
            if (array == null || !array.isArray) return list;
            for (int i = 0; i < array.arraySize; i++) list.Add(array.GetArrayElementAtIndex(i).objectReferenceValue as GameObject);
            return list;
        }

        // ---------------------------------------------------------------- UI: can the player tap it?

        /// <summary>
        /// The UI element that takes every tap meant for this one: active, a raycast target (its Graphic's m_RaycastTarget on,
        /// not under a CanvasGroup that blocks raycasts off), in the same Canvas, drawn after it (later in the hierarchy, so on
        /// top) and covering its whole area. Its own children don't count (their taps reach it). Null = it can be tapped.
        /// No UI package reference: plain engine types plus the serialized field, so it works in every game.
        /// </summary>
        internal static GameObject CoveredBy(GameObject go)
        {
            var rt = go != null ? go.transform as RectTransform : null;
            if (rt == null || !go.activeInHierarchy) return null;
            var canvas = go.GetComponentInParent<Canvas>();
            if (canvas == null) return null;
            var mine = WorldRect(rt);
            if (mine.width <= 0f || mine.height <= 0f) return null;
            float ex = mine.width * 0.01f, ey = mine.height * 0.01f;
            bool after = false;
            foreach (var t in canvas.GetComponentsInChildren<RectTransform>(false)) // depth-first = draw order inside one Canvas
            {
                if (t == rt) { after = true; continue; }
                if (!after || t.IsChildOf(rt)) continue;
                if (t.GetComponentInParent<Canvas>() != canvas) continue; // a nested Canvas sorts on its own
                if (!BlocksRaycasts(t.gameObject)) continue;
                var r = WorldRect(t);
                if (r.xMin <= mine.xMin + ex && r.yMin <= mine.yMin + ey && r.xMax >= mine.xMax - ex && r.yMax >= mine.yMax - ey)
                    return t.gameObject;
            }
            return null;
        }

        static bool BlocksRaycasts(GameObject g)
        {
            bool target = false;
            foreach (var b in g.GetComponents<Behaviour>())
            {
                if (b == null || !b.enabled) continue;
                var p = new SerializedObject(b).FindProperty("m_RaycastTarget"); // UI Graphic (Image, Text, TMP…)
                if (p != null && p.propertyType == SerializedPropertyType.Boolean && p.boolValue) { target = true; break; }
            }
            if (!target) return false;
            foreach (var grp in g.GetComponentsInParent<CanvasGroup>())
            {
                if (!grp.enabled) continue;
                if (!grp.blocksRaycasts) return false;
                if (grp.ignoreParentGroups) break;
            }
            return true;
        }

        static Rect WorldRect(RectTransform t)
        {
            var c = new Vector3[4];
            t.GetWorldCorners(c);
            return Rect.MinMaxRect(Mathf.Min(c[0].x, c[2].x), Mathf.Min(c[0].y, c[2].y), Mathf.Max(c[0].x, c[2].x), Mathf.Max(c[0].y, c[2].y));
        }

        /// <summary>The covering element's name for a report: the button it belongs to when it's part of one.</summary>
        internal static string CoverName(GameObject cover)
        {
            for (var t = cover.transform; t != null; t = t.parent)
                if (t.GetComponents<Component>().Any(c => c != null && c.GetType().Name.EndsWith("Button")))
                    return HierarchyPath(t);
            return HierarchyPath(cover.transform);
        }

        // ---------------------------------------------------------------- scene / object discovery

        internal static List<Scene> OpenCandidateScenes(GenZTestSuitConfig cfg, ReportSection env, List<Scene> opened)
        {
            var paths = new List<string>();
            if (cfg.sdkScene != null)
                paths.Add(AssetDatabase.GetAssetPath(cfg.sdkScene));
            else
            {
                // Auto: first enabled build scenes, preferring Consent/Splash-like names.
                var build = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).Take(3).ToList();
                paths.AddRange(build.Where(p => Regex.IsMatch(System.IO.Path.GetFileNameWithoutExtension(p), "consent|splash|loading|init|boot", RegexOptions.IgnoreCase)));
                paths.AddRange(build.Take(2).Where(p => !paths.Contains(p)));
            }

            var scenes = new List<Scene>();
            foreach (var path in paths)
            {
                var scene = SceneManager.GetSceneByPath(path);
                if (!(scene.IsValid() && scene.isLoaded))
                {
                    if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) continue;
                    scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                    opened.Add(scene);
                }
                scenes.Add(scene);
            }

            if (scenes.Count == 0)
                env.Add("SDK scene", CheckStatus.Fail, "", "No SDK scene set and no usable scenes in Build Settings");
            return scenes;
        }

        internal static GameObject FindAdsObject(GenZTestSuitConfig cfg, ReportSection env, List<Scene> scenes)
        {
            if (scenes.Count == 0) return null;

            var adsRules = cfg.rules.Where(r => r.target == RuleTarget.AdsObject).ToList();
            GameObject best = null;
            int bestScore = 0;
            string how = null;
            var wantedName = (cfg.adsObjectName ?? "").Trim();

            foreach (var scene in scenes)
            foreach (var go in AllObjects(scene))
            {
                // Configured name (case-insensitive) wins outright; otherwise score by SDK scripts + Ads-like name.
                int scripts = adsRules.Count(r => FindComponent(go, r.scriptNames) != null);
                bool named = wantedName.Length > 0 && string.Equals(go.name.Trim(), wantedName, StringComparison.OrdinalIgnoreCase);
                int score = (named ? 1000 : 0) + scripts * 10 + (AdsNameRegex.IsMatch(go.name.Trim()) ? 5 : 0);

                if (score > bestScore)
                {
                    best = go; bestScore = score;
                    how = named ? $"matched name \"{wantedName}\" ({scripts} of {adsRules.Count} SDK scripts on it)"
                        : $"auto-detected ({scripts} of {adsRules.Count} SDK scripts on it)";
                }
            }

            if (best == null)
            {
                env.Add("SDK scene", CheckStatus.Fail, string.Join(", ", scenes.Select(s => s.name)),
                    "Ads object not found in these scenes. Set the SDK scene and/or Ads object name in Settings.");
                return null;
            }

            LastScenePath = best.scene.path;
            LastAdsObjectPath = HierarchyPath(best.transform);
            bool nameMissed = wantedName.Length > 0 && bestScore < 1000;
            env.Add("SDK scene", CheckStatus.Pass, best.scene.name, best.scene.path);
            env.Add("Ads object", nameMissed ? CheckStatus.Warn : CheckStatus.Pass, LastAdsObjectPath,
                (nameMissed ? $"No object named \"{wantedName}\" — " : "") + how
                + (best.activeInHierarchy ? "" : ConsentStartedObjects(scenes).Contains(best) ? " · inactive in the scene, started by ConsentManager (GenZ Ads " + GenZTestSuitInfo.AdsV + ")" : " · note: object is inactive"));
            return best;
        }

        internal static IEnumerable<GameObject> AllObjects(Scene scene)
        {
            foreach (var root in scene.GetRootGameObjects())
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                yield return t.gameObject;
        }

        internal static bool NameMatches(string actual, string[] names) =>
            names != null && names.Any(n => string.Equals(actual, n, StringComparison.OrdinalIgnoreCase));

        internal static Component FindComponent(GameObject go, string[] scriptNames)
        {
            foreach (var c in go.GetComponents<Component>())
                if (c != null && NameMatches(c.GetType().Name, scriptNames))
                    return c;
            return null;
        }

        internal static string HierarchyPath(Transform t) => t.parent == null ? t.name : HierarchyPath(t.parent) + "/" + t.name;

        /// <summary>
        /// The component or settings asset a rule points at, found the same way the checks find it (Ads object and its
        /// children; SDK scene first, by name then by script; the asset under the rule's folder first). Null if missing.
        /// </summary>
        internal static Object ResolveRule(ScriptRule rule, List<Scene> scenes, GameObject ads)
        {
            switch (rule.target)
            {
                case RuleTarget.AdsObject:
                    if (ads == null) return null;
                    return FindComponent(ads, rule.scriptNames)
                           ?? ads.GetComponentsInChildren<Component>(true).FirstOrDefault(c => c != null && NameMatches(c.GetType().Name, rule.scriptNames));
                case RuleTarget.SceneObject:
                {
                    var ordered = scenes.OrderBy(s => ads != null && s == ads.scene ? 0 : 1).ToList();
                    var go = ordered.SelectMany(AllObjects).FirstOrDefault(o => NameMatches(o.name.Trim(), rule.objectNames) && FindComponent(o, rule.scriptNames) != null)
                             ?? ordered.SelectMany(AllObjects).FirstOrDefault(o => FindComponent(o, rule.scriptNames) != null);
                    return go == null ? null : FindComponent(go, rule.scriptNames);
                }
                default:
                {
                    var folder = (rule.assetFolder ?? "").Trim('/');
                    Object fallback = null;
                    foreach (var name in rule.assetNames)
                    foreach (var guid in AssetDatabase.FindAssets(name))
                    {
                        var path = AssetDatabase.GUIDToAssetPath(guid);
                        if (!path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(System.IO.Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase)) continue;
                        var asset = AssetDatabase.LoadMainAssetAtPath(path);
                        if (asset == null || !NameMatches(asset.GetType().Name, rule.scriptNames)) continue;
                        if (folder.Length == 0 || path.Replace('\\', '/').IndexOf("/" + folder + "/", StringComparison.OrdinalIgnoreCase) >= 0) return asset;
                        fallback = fallback ?? asset;
                    }
                    return fallback;
                }
            }
        }

        // ---------------------------------------------------------------- rule targets

        static void CheckAdsObjectRule(TestReport report, ScriptRule rule, GameObject ads, List<Scene> scenes, RunContext ctx)
        {
            var section = report.Section(rule.label, TestStage.Integration);
            if (ads == null)
            {
                section.Add("Script attached", CheckStatus.Fail, string.Join(" / ", rule.scriptNames), "Ads object not found (see Environment)");
                return;
            }

            var comp = FindComponent(ads, rule.scriptNames);
            string where = "on " + ads.name;
            var status = CheckStatus.Pass;
            if (comp == null)
            {
                // Not on the Ads object itself — look in its children before failing.
                comp = ads.GetComponentsInChildren<Component>(true).FirstOrDefault(c => c != null && NameMatches(c.GetType().Name, rule.scriptNames));
                if (comp != null) { where = "on child " + HierarchyPath(comp.transform); status = CheckStatus.Warn; }
            }
            if (comp == null)
            {
                // GenZ Ads v1.33 puts FirebaseManager (+ RemoteConfigManager) and unityInApp on their own objects in the same scene,
                // started by ConsentManager: look in the SDK scenes too (inactive objects included).
                comp = scenes.Where(s => s.IsValid() && s.isLoaded).OrderBy(s => s == ads.scene ? 0 : 1).SelectMany(AllObjects)
                    .Select(o => FindComponent(o, rule.scriptNames)).FirstOrDefault(c => c != null);
                if (comp != null)
                {
                    bool started = ctx.startedByConsent.Contains(comp.gameObject) || comp.GetComponentsInParent<Transform>(true).Any(t => ctx.startedByConsent.Contains(t.gameObject));
                    where = $"on its own object {comp.gameObject.scene.name} › {HierarchyPath(comp.transform)}"
                            + (ctx.v133 ? " (GenZ Ads " + GenZTestSuitInfo.AdsV + " layout" + (started ? ", started by ConsentManager)" : ")")
                                        : " — GenZ Ads v1.32 keeps it on the Ads object");
                    status = ctx.v133 ? CheckStatus.Pass : CheckStatus.Warn;
                }
            }

            if (comp == null)
            {
                var missing = ads.GetComponents<Component>().Any(c => c == null) ? " (the object has a Missing Script — check compile errors)" : "";
                section.Add("Script attached", rule.required ? CheckStatus.Fail : CheckStatus.Warn, string.Join(" / ", rule.scriptNames),
                    "Not found on the Ads object or any object in " + string.Join(", ", scenes.Where(s => s.IsValid()).Select(s => s.name)) + missing);
                return;
            }

            section.Add("Script attached", status, comp.GetType().Name, where);
            CheckFields(section, rule, new SerializedObject(comp), ctx);
        }

        static void CheckSceneObjectRule(TestReport report, ScriptRule rule, List<Scene> scenes, Scene sdkScene, RunContext ctx)
        {
            var section = report.Section(rule.label, TestStage.Integration);
            var missStatus = rule.required ? CheckStatus.Fail : CheckStatus.Warn;
            if (scenes.Count == 0)
            {
                section.Add("Object in scene", missStatus, string.Join(" / ", rule.objectNames), "No SDK scene available");
                return;
            }

            // SDK scene first, then the other candidate scenes; by name first, then by component.
            var ordered = scenes.OrderBy(s => s == sdkScene ? 0 : 1).ToList();
            GameObject go = null;
            foreach (var s in ordered)
            {
                go = AllObjects(s).FirstOrDefault(o => NameMatches(o.name.Trim(), rule.objectNames));
                if (go != null) break;
            }
            bool byComponent = false;
            if (go == null && rule.scriptNames != null && rule.scriptNames.Length > 0)
                foreach (var s in ordered)
                {
                    go = AllObjects(s).FirstOrDefault(o => FindComponent(o, rule.scriptNames) != null);
                    if (go != null) { byComponent = true; break; }
                }

            if (go == null)
            {
                section.Add("Object in scene", missStatus, string.Join(" / ", rule.objectNames),
                    "Not found in " + string.Join(", ", scenes.Select(s => s.name)));
                return;
            }

            var objStatus = CheckStatus.Pass;
            var notes = new List<string> { "in " + go.scene.name };
            if (sdkScene.IsValid() && go.scene != sdkScene) { objStatus = CheckStatus.Warn; notes.Add("not in the SDK scene " + sdkScene.name); }
            if (byComponent) { objStatus = CheckStatus.Warn; notes.Add("found by its script — expected name " + string.Join(" / ", rule.objectNames)); }
            if (rule.expectPrefab)
            {
                if (PrefabUtility.IsPartOfPrefabInstance(go))
                    notes.Add("prefab instance of " + System.IO.Path.GetFileNameWithoutExtension(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go)));
                else { objStatus = Worse(objStatus, CheckStatus.Warn); notes.Add("not a prefab instance"); }
            }
            section.Add("Object in scene", objStatus, HierarchyPath(go.transform), string.Join(" · ", notes));

            if (rule.mustBeActive)
            {
                var active = go.activeSelf;
                // v1.33: SDK objects start inactive and ConsentManager switches them on (Analytical / Monetization Objects).
                bool started = go.GetComponentsInParent<Transform>(true).Any(t => ctx.startedByConsent.Contains(t.gameObject));
                if (!go.activeInHierarchy && started)
                    section.Add("Object is active", CheckStatus.Pass, "started by ConsentManager",
                        "Inactive in the scene; ConsentManager switches it on (it's in its Analytical / Monetization Objects)");
                else
                    section.Add("Object is active", active && go.activeInHierarchy ? CheckStatus.Pass : CheckStatus.Fail,
                        "SetActive = " + (active ? "true" : "false"),
                        !active ? "Enable the object (SetActive true), or add it to ConsentManager's Analytical / Monetization Objects so it's started there"
                        : go.activeInHierarchy ? "OK" : "A parent object is inactive");
            }

            if (rule.scriptNames == null || rule.scriptNames.Length == 0) return;
            var comp = FindComponent(go, rule.scriptNames);
            if (comp == null)
            {
                section.Add("Script attached", missStatus, string.Join(" / ", rule.scriptNames), "Not on " + go.name);
                return;
            }
            section.Add("Script attached", CheckStatus.Pass, comp.GetType().Name, "on " + go.name);
            CheckFields(section, rule, new SerializedObject(comp), ctx);
        }

        static void CheckAssetRule(TestReport report, ScriptRule rule, RunContext ctx)
        {
            var section = report.Section(rule.label, TestStage.Integration);
            var missStatus = rule.required ? CheckStatus.Fail : CheckStatus.Warn;

            // Every .asset with one of the expected file names whose ScriptableObject class matches.
            var found = new List<(string path, Object asset)>();
            foreach (var name in rule.assetNames)
            foreach (var guid in AssetDatabase.FindAssets(name))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(System.IO.Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase)) continue;
                var asset = AssetDatabase.LoadMainAssetAtPath(path);
                if (asset != null && NameMatches(asset.GetType().Name, rule.scriptNames) && found.All(f => f.path != path))
                    found.Add((path, asset));
            }

            if (found.Count == 0)
            {
                section.Add("Settings asset", missStatus, string.Join(" / ", rule.assetNames),
                    $"No {string.Join(" / ", rule.scriptNames)} asset found" + (string.IsNullOrEmpty(rule.assetFolder) ? "" : $" (expected under {rule.assetFolder})"));
                return;
            }

            // Prefer the one inside the expected folder.
            var folder = (rule.assetFolder ?? "").Trim('/');
            var inFolder = found.Where(f => folder.Length == 0 || f.path.Replace('\\', '/').IndexOf("/" + folder + "/", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            var pick = inFolder.Count > 0 ? inFolder[0] : found[0];
            var status = inFolder.Count > 0 ? CheckStatus.Pass : CheckStatus.Fail;
            var note = inFolder.Count > 0 ? "OK" : $"Not under {rule.assetFolder} — the SDK can't load it at runtime";
            if (inFolder.Count > 1) { status = CheckStatus.Warn; note = "Several copies: " + string.Join(", ", inFolder.Select(f => f.path)); }
            section.Add("Settings asset", status, pick.path, note);

            CheckFields(section, rule, new SerializedObject(pick.asset), ctx);
        }

        // ---------------------------------------------------------------- fields

        static void CheckFields(ReportSection section, ScriptRule rule, SerializedObject so, RunContext ctx)
        {
            foreach (var field in rule.fields)
            {
                // ID values go to step 1; switches, expected values and numbers are integration settings (step 2).
                section.stage = IsIdKind(field.kind) ? TestStage.Ids : TestStage.Integration;
                CheckField(section, rule, field, so, ctx);
            }
            section.stage = TestStage.Integration;
        }

        static void CheckField(ReportSection section, ScriptRule rule, FieldRule f, SerializedObject so, RunContext ctx)
        {
            var prop = FindProperty(so, f.fieldNames);
            if (prop == null)
            {
                if (f.required)
                    section.Add(f.label, CheckStatus.Fail, "", "Field not found. Tried: " + string.Join(", ", f.fieldNames) + " — add the real name in the config rules");
                return; // optional fields (e.g. isTestIdOn) are simply skipped when a project doesn't have them
            }

            switch (f.kind)
            {
                case FieldKind.MustBeFalse:
                case FieldKind.MustBeTrue:
                {
                    bool want = f.kind == FieldKind.MustBeTrue;
                    bool isBool = prop.propertyType == SerializedPropertyType.Boolean;
                    bool ok = isBool && prop.boolValue == want;
                    section.Add(f.label, ok ? CheckStatus.Pass : CheckStatus.Fail, prop.name + " = " + (isBool ? (prop.boolValue ? "true" : "false") : prop.propertyType.ToString()),
                        ok ? "OK" : isBool ? $"Must be {(want ? "ON" : "OFF")}" : "Not a bool field");
                    return;
                }
                case FieldKind.Expected:
                {
                    var actual = DisplayValue(prop);
                    bool ok = string.Equals(actual.Trim(), (f.expectedValue ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
                    section.Add(f.label, ok ? CheckStatus.Pass : CheckStatus.Fail, prop.name + " = " + actual, ok ? "OK" : "Must be " + f.expectedValue);
                    return;
                }
                case FieldKind.InAppList:
                    CheckInAppList(section, f, prop, ctx.sheet);
                    return;
                case FieldKind.NumberAboveZero:
                {
                    bool isNumber = prop.propertyType == SerializedPropertyType.Integer || prop.propertyType == SerializedPropertyType.Float;
                    double v = prop.propertyType == SerializedPropertyType.Float ? prop.floatValue : prop.intValue;
                    section.Add(f.label, isNumber && v > 0 ? CheckStatus.Pass : CheckStatus.Fail, prop.name + " = " + DisplayValue(prop),
                        !isNumber ? "Not a number field" : v > 0 ? "OK (used until Remote Config overrides it)" : "Must be greater than 0");
                    return;
                }
            }

            // String IDs (optionally picked from a per-platform list).
            string raw;
            string pickNote = null;
            string writePath = prop.propertyType == SerializedPropertyType.String ? prop.propertyPath : null; // where Auto Apply writes
            if (!string.IsNullOrEmpty(f.platformListField))
            {
                raw = PlatformValue(so, prop, f, out pickNote, out writePath);
                if (raw == null)
                {
                    section.Add(f.label, f.required ? CheckStatus.Fail : CheckStatus.Warn, "", pickNote);
                    return;
                }
            }
            else
                raw = prop.propertyType == SerializedPropertyType.String ? prop.stringValue ?? "" : "";

            var value = raw.Trim();
            var status = CheckStatus.Pass;
            var notes = new List<string>();
            if (pickNote != null) notes.Add(pickNote);

            if (value.Length == 0)
            {
                status = f.required ? CheckStatus.Fail : CheckStatus.Warn;
                notes.Add("Empty");
            }
            else
            {
                // Any space, tab or line break breaks an ID at runtime, even at the ends.
                var ws = WhitespaceNote(raw);
                if (ws != null) { status = CheckStatus.Fail; notes.Add(ws); }

                var formatNote = CheckFormat(f.kind, value, out var formatStatus);
                status = Worse(status, formatStatus);
                notes.Add(formatNote);

                if ((f.kind == FieldKind.AdMobUnitId || f.kind == FieldKind.MaxUnitId) && formatStatus != CheckStatus.Fail)
                {
                    if (ctx.idOwners.TryGetValue(value, out var other))
                    {
                        status = Worse(status, CheckStatus.Warn);
                        notes.Add("Same ID as " + other);
                    }
                    else ctx.idOwners[value] = section.title + " › " + f.label;
                }
            }

            // Must equal another field (e.g. AppLovin's AdMob App ID == Google Mobile Ads' App ID).
            if (!string.IsNullOrEmpty(f.sameAs))
            {
                if (!ctx.values.TryGetValue(f.sameAs, out var other))
                {
                    status = Worse(status, CheckStatus.Warn);
                    notes.Add($"Can't compare with {f.sameAs} (not read)");
                }
                else if (other == value) notes.Add("Same as " + f.sameAs);
                else
                {
                    status = CheckStatus.Fail;
                    notes.Add($"Differs from {f.sameAs} ({Shorten(other, 40)})");
                }
            }
            ctx.values[rule.label + "/" + f.label] = value;

            if (ctx.sheet != null && f.sheetColumns != null && f.sheetColumns.Length > 0)
            {
                var expected = ctx.sheet.Lookup(f.sheetColumns, out var col);
                if (expected == null && f.kind == FieldKind.MaxSdkKey)
                {
                    // One SDK key per AppLovin account: the studio sheet keeps it in a single unlabeled cell.
                    expected = ctx.sheet.FindUniqueCell(MaxSdkKeyRegex);
                    col = "the sheet's SDK key cell";
                }
                if (expected == null)
                {
                    status = Worse(status, CheckStatus.Warn);
                    notes.Add("No sheet column (tried " + string.Join(", ", f.sheetColumns) + ")");
                }
                else if (expected.Length == 0)
                {
                    status = Worse(status, CheckStatus.Warn);
                    notes.Add($"Sheet column \"{col}\" is empty");
                }
                else
                {
                    var cmp = f.kind == FieldKind.MaxUnitId || f.kind == FieldKind.AppMetricaApiKey ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    if (string.Equals(expected, value, cmp)) notes.Add("Matches sheet");
                    else
                    {
                        status = CheckStatus.Fail;
                        notes.Add($"Sheet expects {Shorten(expected, 48)}");
                    }
                    // Wrong, empty or padded with whitespace: Auto Apply can write the sheet value.
                    if (!string.Equals(expected, raw, cmp) && writePath != null && AddFix(ctx, so.targetObject, writePath, rule.label + " › " + f.label, raw, expected, f.kind))
                        notes.Add("Auto Apply can set it");
                }
            }

            section.Add(f.label, status, f.kind == FieldKind.MaxSdkKey || f.kind == FieldKind.GameAnalyticsSecretKey ? Shorten(value, 14) : value,
                string.Join(" · ", notes));
        }

        /// <summary>Picks the element of a per-platform list (e.g. GameAnalytics gameKey[i] where Platforms[i] == Android).</summary>
        static string PlatformValue(SerializedObject so, SerializedProperty list, FieldRule f, out string note, out string elementPath)
        {
            note = null;
            elementPath = null;
            var platforms = so.FindProperty(f.platformListField);
            if (platforms == null || !platforms.isArray)
            {
                note = $"Platform list '{f.platformListField}' not found";
                return null;
            }

            int index = -1;
            for (int i = 0; i < platforms.arraySize && index < 0; i++)
                foreach (var name in (f.platformName ?? "").Split('|')) // "IPhonePlayer|iOS"; "I Phone Player" = "IPhonePlayer"
                    if (index < 0 && GenZSheetReader.Normalize(DisplayValue(platforms.GetArrayElementAtIndex(i))) == GenZSheetReader.Normalize(name))
                        index = i;

            if (index < 0)
            {
                note = $"{f.platformName} platform is not added";
                return null;
            }
            if (!list.isArray || index >= list.arraySize)
            {
                note = $"No {list.name} entry for {f.platformName}";
                return null;
            }
            note = f.platformName + " platform";
            var el = list.GetArrayElementAtIndex(index);
            if (el.propertyType == SerializedPropertyType.String) elementPath = el.propertyPath;
            return el.stringValue ?? "";
        }

        /// <summary>Remembers where a sheet value must be written: an asset, or a component in a scene (by hierarchy path).</summary>
        static bool AddFix(RunContext ctx, Object target, string propertyPath, string label, string current, string expected, FieldKind kind)
        {
            var fix = new IdFix { label = label, propertyPath = propertyPath, current = current, expected = expected,
                secret = kind == FieldKind.MaxSdkKey || kind == FieldKind.GameAnalyticsSecretKey };
            if (target is Component comp)
            {
                if (!comp.gameObject.scene.IsValid() || string.IsNullOrEmpty(comp.gameObject.scene.path)) return false;
                fix.scenePath = comp.gameObject.scene.path;
                fix.objectPath = HierarchyPath(comp.transform);
                fix.componentType = comp.GetType().Name;
            }
            else
            {
                fix.assetPath = AssetDatabase.GetAssetPath(target);
                if (string.IsNullOrEmpty(fix.assetPath)) return false;
            }
            ctx.fixes.Add(fix);
            return true;
        }

        static string WhitespaceNote(string raw)
        {
            if (!raw.Any(char.IsWhiteSpace)) return null;
            if (raw.Length > 0 && (char.IsWhiteSpace(raw[0]) || char.IsWhiteSpace(raw[raw.Length - 1])))
                return "Has a space/tab/line break at the start or end";
            return "Contains a space/tab/line break";
        }

        static string CheckFormat(FieldKind kind, string v, out CheckStatus status)
        {
            status = CheckStatus.Pass;
            switch (kind)
            {
                case FieldKind.AdMobUnitId:
                    if (v.StartsWith(GoogleTestPublisher)) { status = CheckStatus.Fail; return "Google sample/test ID"; }
                    if (v.Contains("~")) { status = CheckStatus.Fail; return "This is an AdMob App ID (~), not an ad unit ID (/)"; }
                    if (!AdMobUnitRegex.IsMatch(v)) { status = CheckStatus.Warn; return "Unexpected AdMob format"; }
                    return "Format OK";
                case FieldKind.AdMobAppId:
                    if (v.StartsWith(GoogleTestPublisher)) { status = CheckStatus.Fail; return "Google sample/test App ID"; }
                    if (v.Contains("/")) { status = CheckStatus.Fail; return "This is an ad unit ID (/), not an App ID (~)"; }
                    if (!AdMobAppRegex.IsMatch(v)) { status = CheckStatus.Warn; return "Unexpected AdMob App ID format"; }
                    return "Format OK";
                case FieldKind.MaxUnitId:
                    if (!MaxUnitRegex.IsMatch(v)) { status = CheckStatus.Warn; return "Unexpected MAX ad unit format (16 hex chars)"; }
                    return "Format OK";
                case FieldKind.MaxSdkKey:
                    if (!MaxSdkKeyRegex.IsMatch(v)) { status = CheckStatus.Warn; return $"Unexpected SDK key format ({v.Length} chars, usually 86)"; }
                    return "Format OK";
                case FieldKind.AdjustToken:
                    if (!AdjustTokenRegex.IsMatch(v)) { status = CheckStatus.Warn; return "Unexpected Adjust token format (12 lowercase letters/digits)"; }
                    return "Format OK";
                case FieldKind.GameAnalyticsGameKey:
                    if (!GaGameKeyRegex.IsMatch(v)) { status = CheckStatus.Warn; return "Unexpected game key format (32 hex chars)"; }
                    return "Format OK";
                case FieldKind.GameAnalyticsSecretKey:
                    if (!GaSecretKeyRegex.IsMatch(v)) { status = CheckStatus.Warn; return "Unexpected secret key format (40 hex chars)"; }
                    return "Format OK";
                case FieldKind.AppMetricaApiKey:
                    if (!AppMetricaKeyRegex.IsMatch(v)) { status = CheckStatus.Warn; return "Unexpected AppMetrica API key format (8-4-4-4-12 hex)"; }
                    return "Format OK";
                default:
                    return "Set";
            }
        }

        static void CheckInAppList(ReportSection section, FieldRule f, SerializedProperty prop, GenZSheetReader sheet)
        {
            var ids = new List<string>();
            var spaced = new List<string>();
            if (prop.isArray && prop.propertyType != SerializedPropertyType.String)
            {
                for (int i = 0; i < prop.arraySize; i++)
                {
                    var el = prop.GetArrayElementAtIndex(i);
                    string id = el.propertyType == SerializedPropertyType.String ? el.stringValue
                        : (FindRelative(el, "Id", "productId", "ID", "key", "sku")?.stringValue);
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    if (id.Any(char.IsWhiteSpace)) spaced.Add(id.Trim());
                    ids.Add(id.Trim());
                }
            }

            var status = ids.Count == 0 ? CheckStatus.Fail : CheckStatus.Pass;
            var notes = new List<string> { ids.Count == 0 ? "No in-app ID set" : ids.Count + " product(s)" };

            if (spaced.Count > 0) { status = CheckStatus.Fail; notes.Add("Contain a space/tab/line break: " + string.Join(", ", spaced)); }
            var bad = ids.Where(id => !PlayProductRegex.IsMatch(id)).ToList();
            if (bad.Count > 0) { status = Worse(status, CheckStatus.Warn); notes.Add("Not valid Google Play IDs (lowercase a-z 0-9 . _): " + string.Join(", ", bad)); }
            var dup = ids.GroupBy(x => x).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (dup.Count > 0) { status = Worse(status, CheckStatus.Warn); notes.Add("Duplicates: " + string.Join(", ", dup)); }

            if (sheet != null && f.sheetColumns != null && f.sheetColumns.Length > 0)
            {
                var expected = sheet.Lookup(f.sheetColumns, out var col);
                if (string.IsNullOrWhiteSpace(expected))
                {
                    status = Worse(status, CheckStatus.Warn);
                    notes.Add(expected == null ? "No sheet column for in-app IDs" : $"Sheet column \"{col}\" is empty");
                }
                else
                {
                    var want = expected.Split(new[] { ',', ';', '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
                    var missing = want.Where(w => !ids.Contains(w)).ToList();
                    var extra = ids.Where(i => !want.Contains(i)).ToList();
                    if (missing.Count > 0) { status = CheckStatus.Fail; notes.Add("Missing from project: " + string.Join(", ", missing)); }
                    if (extra.Count > 0) { status = Worse(status, CheckStatus.Warn); notes.Add("Not in sheet: " + string.Join(", ", extra)); }
                    if (missing.Count == 0 && extra.Count == 0) notes.Add("Matches sheet");
                }
            }

            section.Add(f.label, status, string.Join(", ", ids), string.Join(" · ", notes));
        }

        // ---------------------------------------------------------------- helpers

        internal static SerializedProperty FindProperty(SerializedObject so, string[] names)
        {
            var wanted = names.Select(GenZSheetReader.Normalize).ToList();
            var it = so.GetIterator();
            // Top-level fields only, including [HideInInspector] ones; first match in the order the names are listed wins.
            var found = new Dictionary<string, SerializedProperty>();
            if (it.Next(true))
                do
                {
                    var key = GenZSheetReader.Normalize(it.name);
                    if (wanted.Contains(key) && !found.ContainsKey(key)) found[key] = it.Copy();
                } while (it.Next(false));

            foreach (var w in wanted)
                if (found.TryGetValue(w, out var p)) return p;
            return null;
        }

        static SerializedProperty FindRelative(SerializedProperty el, params string[] names)
        {
            foreach (var n in names)
            {
                var p = el.FindPropertyRelative(n);
                if (p != null && p.propertyType == SerializedPropertyType.String) return p;
            }
            return null;
        }

        /// <summary>A property's value as text: enum name, true/false, number or string.</summary>
        internal static string DisplayValue(SerializedProperty p)
        {
            switch (p.propertyType)
            {
                case SerializedPropertyType.Enum:
                    return p.enumValueIndex >= 0 && p.enumValueIndex < p.enumNames.Length ? p.enumNames[p.enumValueIndex] : p.intValue.ToString();
                case SerializedPropertyType.Boolean: return p.boolValue ? "true" : "false";
                case SerializedPropertyType.Integer: return p.intValue.ToString();
                case SerializedPropertyType.Float: return p.doubleValue.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
                case SerializedPropertyType.String: return p.stringValue ?? "";
                default: return p.propertyType.ToString();
            }
        }

        static bool IsIdKind(FieldKind k) =>
            k != FieldKind.MustBeFalse && k != FieldKind.MustBeTrue && k != FieldKind.Expected && k != FieldKind.NumberAboveZero;

        static CheckStatus Worse(CheckStatus a, CheckStatus b) => a > b ? a : b;

        static string Shorten(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max / 2) + "…" + s.Substring(s.Length - max / 2 + 1);
    }
}
