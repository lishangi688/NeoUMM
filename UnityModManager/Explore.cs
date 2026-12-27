using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        /// <summary>
        /// The NeoUMM installer's copy in the game folder (NeoUMM/bin/neoumm), which the installer puts there. Finding,
        /// installing and updating mods is its work; the window only asks it and shows the answer. Mono can't unload a
        /// mod, so what it installs while the game runs is queued, and applied as the next start begins.
        /// </summary>
        internal static class Installer
        {
            static string root => GameRootDir;
            static string program => Path.Combine(Path.Combine(Path.Combine(root, "NeoUMM"), "bin"), Path.DirectorySeparatorChar == '\\' ? "neoumm.exe" : "neoumm");
            static readonly Queue<Action> done = new Queue<Action>();

            public static bool Available => File.Exists(program);

            /// <summary>What the last start applied, for the log (the logger isn't up yet when it runs).</summary>
            public static string BootLog;

            // An argument as one word: without the characters that would end it. Callers put values after "--" or as
            // "--option=value", so one starting with '-' can't become a flag.
            public static string Word(string text) => "\"" + (text ?? "").Replace("\"", "").Replace("\\", "").Trim() + "\"";

            static int Run(string args, int timeout, out string output, out string error, Action<string> onLine = null, Action<int> progress = null)
            {
                // Avoid a trailing backslash escaping the closing quote in Windows argv parsing.
                var gameArg = root.Length > 3 ? root.TrimEnd('\\', '/') : root.EndsWith("\\", StringComparison.Ordinal) ? root + "\\" : root;
                var info = new ProcessStartInfo(program, "--cli --game \"" + gameArg + "\" " + args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = root,
                };
                if (progress != null)
                    info.EnvironmentVariables["NEOUMM_PROGRESS"] = "1";
                using (var p = Process.Start(info))
                {
                    // Both are read as they come: a full pipe nobody reads would stop the program.
                    var err = new StringBuilder();
                    p.ErrorDataReceived += (s, e) =>
                    {
                        const string prefix = "NEOUMM_PROGRESS ";
                        if (e.Data == null) return;
                        if (progress != null && e.Data.StartsWith(prefix, StringComparison.Ordinal)
                            && int.TryParse(e.Data.Substring(prefix.Length), out var value) && value >= -1 && value <= 100)
                        {
                            lock (done) done.Enqueue(() => progress(value));
                        }
                        else lock (err) err.AppendLine(e.Data);
                    };
                    p.BeginErrorReadLine();
                    string text = null;
                    var read = new Thread(() =>
                    {
                        try
                        {
                            if (onLine == null)
                                text = p.StandardOutput.ReadToEnd();
                            else
                                while (p.StandardOutput.ReadLine() is string line)
                                    lock (done) done.Enqueue(() => onLine(line));
                        }
                        catch (Exception) { }
                    }) { IsBackground = true };
                    read.Start();
                    if (!p.WaitForExit(timeout))
                    {
                        try { p.Kill(); } catch (Exception) { }
                        output = "";
                        error = "timed out";
                        return -1;
                    }
                    p.WaitForExit();
                    read.Join(2000);
                    output = text ?? "";
                    lock (err) error = err.ToString().Trim();
                    return p.ExitCode;
                }
            }

            /// <summary>Runs a command in the background; <paramref name="then"/> gets (worked, output or error) on the main thread.</summary>
            public static void Ask(string args, Action<bool, string> then, Action<string> onLine = null, Action<int> progress = null)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    bool ok;
                    string text;
                    try
                    {
                        ok = Run(args, 120000, out var output, out var error, onLine, progress) == 0;
                        text = ok ? output : error;
                    }
                    catch (Exception e)
                    {
                        ok = false;
                        text = e.Message;
                    }
                    if (then != null)
                        lock (done) done.Enqueue(() => then(ok, text));
                });
            }

            /// <summary>Hands finished commands to their callers. Called every frame.</summary>
            public static void Poll()
            {
                while (true)
                {
                    Action next;
                    lock (done)
                    {
                        if (done.Count == 0)
                            return;
                        next = done.Dequeue();
                    }
                    try
                    {
                        next();
                    }
                    catch (Exception e)
                    {
                        Logger.LogException("Installer", e);
                    }
                }
            }

            /// <summary>Starts a detached helper process without waiting or redirecting streams.</summary>
            public static bool StartDetached(string args)
            {
                try
                {
                    if (!Available)
                        return false;
                    var gameArg = root.Length > 3 ? root.TrimEnd('\\', '/') : root.EndsWith("\\", StringComparison.Ordinal) ? root + "\\" : root;
                    var info = new ProcessStartInfo(program, "--cli --game \"" + gameArg + "\" " + args)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = root,
                    };
                    using (var p = Process.Start(info))
                        return p != null;
                }
                catch (Exception e)
                {
                    Logger.LogException("Installer.StartDetached", e);
                    return false;
                }
            }

            /// <summary>
            /// Applies what was queued while the game ran (installs, updates, removals). Called as the game starts, before
            /// any mod is read, so nothing it replaces is in use.
            /// </summary>
            public static void ApplyQueued()
            {
                try
                {
                    if (!Available || !File.Exists(Path.Combine(Path.Combine(root, "NeoUMM"), "pending.json")))
                        return;
                    var code = Run("apply-pending --boot", 60000, out var output, out var error);
                    BootLog = code == 0 ? output.Trim() : "Could not apply queued changes: " + error;
                }
                catch (Exception e)
                {
                    BootLog = "Could not apply queued changes: " + e.Message;
                }
            }
        }

        public partial class UI
        {
            // The installer's answers, read by TinyJson: the names are its JSON keys.
#pragma warning disable 0649
            class FoundBranch
            {
                public string name, version;
                public bool @default;
                internal string Label => string.IsNullOrEmpty(version) ? name : $"{name}   {version}";
            }

            class FoundMod
            {
                // branch: the one the installed mod follows, or the one an install takes when none is picked.
                public string provider, slug, name, version, summary, description, logo, author, installed, branch;
                public Texture2D texture;
                public string rich_description;
                internal string Description => rich_description ?? (string.IsNullOrEmpty(description) ? summary : description)?.Replace('<', '＜');
                public bool compatible, queued;
                public List<FoundBranch> branches;

                internal Rect BranchButton;
                internal string BranchKey => provider + "/" + slug;
                internal string Picked, TargetVersion, PickerLabel;

                // A refresh may remove a branch. Fall back to the CLI's choice (including its beta preference).
                internal void SelectBranch(string pick)
                {
                    var selected = branches?.Find(b => b.name == pick) ?? branches?.Find(b => b.name == branch)
                        ?? branches?.Find(b => b.@default);
                    Picked = selected?.name ?? branch;
                    TargetVersion = selected?.version;
                    if (string.IsNullOrEmpty(TargetVersion) && (selected == null || selected.@default))
                        TargetVersion = version;
                    PickerLabel = string.IsNullOrEmpty(TargetVersion) ? Picked : TargetVersion;
                    if (string.IsNullOrEmpty(installed))
                        return;
                    if (Picked == branch)
                        PickerLabel = installed;
                    else if (!string.IsNullOrEmpty(TargetVersion))
                        PickerLabel = $"{Picked} · {TargetVersion}";
                }
            }

            class FoundLogo
            {
                public int index;
                public string path;
            }

            class FoundProvider
            {
                public string id, name;
            }

            class FoundPage
            {
                public List<FoundMod> mods;
                public bool more;
                public int pages;
                public List<string> errors;
                public List<FoundProvider> providers;
            }

            class FoundUpdate
            {
                public string slug, name, from, to, error;
                public bool queued;
            }

            class FoundUpdates
            {
                public List<FoundUpdate> updates;
                public List<string> errors;
            }

            class FoundRelease
            {
                public string version, url;
            }

            class GitHubLatestRelease
            {
                public string tag_name, html_url;
            }
#pragma warning restore 0649

            static readonly FoundMod[] noMods = new FoundMod[0];

            // mExploreProvider: the id of the provider searched, or empty for all of them.
            string mExploreQuery = "", mExploreError, mExploreProvider = "";
            FoundMod[] mExplore;
            FoundMod mDetailsMod;
            Window_GUI mDetailsWindow;
            static GUIStyle exploreDescription, exploreShade;

#if IL2CPP
            [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
#endif
            void DrawDetailsHeader(Window_GUI popup)
            {
                var mod = mDetailsMod;
                GUILayout.BeginHorizontal();
                if (mod.texture != null)
                {
                    var size = Scale(36);
                    var rect = GUILayoutUtility.GetRect(size, size, GUIStyle.none, GUILayout.ExpandWidth(false));
                    GUI.Label(rect, new GUIContent("", mod.texture, ""), GUIStyle.none);
                    GUILayout.Space(Scale(10));
                }
                GUILayout.Label(mod.name, title, GUILayout.MinWidth(1), GUILayout.ExpandWidth(false));
                GUILayout.FlexibleSpace();
                if (IconButton(Icon.Close, T("close"), button, GUILayout.ExpandWidth(false)))
                    popup.Close();
                GUILayout.EndHorizontal();
                GUILayout.Space(Scale(8));
                GUILayout.Box(GUIContent.none, divider);
            }

            void ClearExplore()
            {
                mBranchMod = null;
                foreach (var mod in mExplore ?? noMods)
                    if (mod.texture != null)
                        Destroy(mod.texture);
                mExplore = null;
                mDetailsWindow?.Close();
            }

            void LoadExploreLogos()
            {
                var page = mExplore;
                var mods = Array.FindAll(page, m => m.logo != null && m.logo.StartsWith("https://", StringComparison.Ordinal) && m.logo.Length <= 2048);
                if (mods.Length == 0)
                    return;
                var args = new StringBuilder("logos --");
                foreach (var mod in mods)
                    args.Append(' ').Append(Installer.Word(mod.logo));
                Installer.Ask(args.ToString(), null, text =>
                {
                    if (page != mExplore)
                        return;
                    var logo = TinyJson.JSONParser.FromJson<FoundLogo>(text);
                    if (logo != null && logo.index >= 0 && logo.index < mods.Length && !string.IsNullOrEmpty(logo.path))
                        mods[logo.index].texture = Utils.LoadTexture(logo.path);
                });
            }
            FoundProvider[] mProviders = new FoundProvider[0];
            int mExplorePage = 1, mExplorePages, mExploreRequest;
            bool mExploreMore, mExploreBusy;
            // Installs asked for in this run: slug to null (working), "" (queued) or the error.
            readonly Dictionary<string, string> mInstalls = new Dictionary<string, string>();
            readonly Dictionary<string, int> mInstallProgress = new Dictionary<string, int>();
            // Different providers can publish the same slug with different branches.
            readonly Dictionary<string, string> mBranches = new Dictionary<string, string>();
            FoundMod mBranchMod;
            Rect mBranchList;
            Vector2 mBranchScroll;
            bool mBranchScrollable;
            readonly int mBranchListId = GetNextWindowId();
            GUI.WindowFunction mBranchListDelegate;

            // Updates the installer knows of (mods it installed), and whether a check or an install of them runs.
            FoundUpdate[] mUpdates = new FoundUpdate[0];
            bool mUpdatesBusy, mUpdatesInstall;
            bool mUpdatesFailed;
            int mUpdateProgress = -1;
            float mUpdatesCurrentUntil;
            // A NeoUMM release newer than this one, which the installer updates to.
            string mNewRelease;
            string mNewReleaseUrl;
            bool mReleaseUpdating;
            int mReleaseProgress = -1;
            bool mReleaseFailed;
            bool mReleaseQueued;
            static bool mPendingWatcherStarted;

            const string LatestReleaseApi = "https://api.github.com/repos/modlist-org/NeoUMM/releases/latest";

            internal static bool TryParseGitHubRelease(string json, Version current, out string newVersion, out string releaseUrl)
            {
                newVersion = null;
                releaseUrl = null;
                if (string.IsNullOrEmpty(json))
                    return false;
                try
                {
                    var found = TinyJson.JSONParser.FromJson<GitHubLatestRelease>(json);
                    var raw = found?.tag_name?.TrimStart('v', 'V');
                    if (string.IsNullOrEmpty(raw))
                        return false;
                    if (ParseVersion(raw) <= current)
                        return false;
                    newVersion = raw;
                    releaseUrl = !string.IsNullOrEmpty(found.html_url) ? found.html_url : "https://github.com/modlist-org/NeoUMM/releases/latest";
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            void Explore(int page)
            {
                mBranchMod = null;
                mExploreBusy = true;
                mExploreError = null;
                var request = ++mExploreRequest;
                var provider = mExploreProvider.Length > 0 ? " --provider=" + Installer.Word(mExploreProvider) : "";
                Installer.Ask("--json search --language=" + Installer.Word(CurrentLanguage) + " --page " + page + provider + " -- " + Installer.Word(mExploreQuery), (ok, text) =>
                {
                    // Answers can come out of order: only the last search's counts.
                    if (request != mExploreRequest)
                        return;
                    mExploreBusy = false;
                    FoundPage found = null;
                    if (ok)
                        found = TinyJson.JSONParser.FromJson<FoundPage>(text);
                    if (found == null || found.mods == null)
                    {
                        mExploreError = ok ? "Could not read the answer." : text;
                        mExplore = mExplore ?? noMods;
                        return;
                    }
                    ClearExplore();
                    mExplore = found.mods.ToArray();
                    foreach (var mod in mExplore)
                    {
                        mBranches.TryGetValue(mod.BranchKey, out var pick);
                        mod.SelectBranch(pick);
                    }
                    LoadExploreLogos();
                    mExplorePage = page;
                    mExplorePages = found.pages;
                    mExploreMore = found.more;
                    // An older installer doesn't name them: then there is nothing to pick.
                    if (found.providers != null)
                        mProviders = found.providers.ToArray();
                    if (found.errors != null && found.errors.Count > 0)
                        mExploreError = string.Join("\n", found.errors.ToArray());
                    var exploreTab = Array.IndexOf(tabs, "Explore");
                    if (exploreTab >= 0 && exploreTab < mScrollPosition.Length)
                        mScrollPosition[exploreTab] = Vector2.zero;
                });
            }

            // An update follows the installed branch even if the user hasn't touched the picker.
#if IL2CPP
            [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
#endif
            void Install(FoundMod mod, string picked)
            {
                if (mod == null || string.IsNullOrEmpty(mod.slug))
                    return;
                mInstalls[mod.slug] = null;
                mInstallProgress[mod.slug] = -1;
                var branch = string.IsNullOrEmpty(picked) ? "" : " --branch=" + Installer.Word(picked);
                Installer.Ask("install --provider=" + Installer.Word(mod.provider) + branch + " -- " + Installer.Word(mod.slug), (ok, text) =>
                {
                    mInstalls[mod.slug] = ok ? "" : (string.IsNullOrEmpty(text) ? "failed" : text);
                    mInstallProgress.Remove(mod.slug);
                    if (!ok)
                        Logger.Error($"Installing {mod.name}: {text}");
                }, progress: p => mInstallProgress[mod.slug] = p);
            }

            /// <summary>Asks the installer for updates of the mods it installed; <paramref name="install"/> also queues them.</summary>
            void CheckInstallerUpdates(bool install)
            {
                if (!Installer.Available || mUpdatesBusy)
                    return;
                mUpdatesBusy = true;
                mUpdatesInstall = install;
                mUpdateProgress = -1;
                mUpdatesFailed = false;
                mUpdatesCurrentUntil = 0;
                Installer.Ask("--json update" + (install ? " --all" : ""), (ok, text) =>
                {
                    mUpdatesBusy = false;
                    var found = ok ? TinyJson.JSONParser.FromJson<FoundUpdates>(text) : null;
                    if (found == null || found.updates == null)
                    {
                        mUpdatesFailed = true;
                        Logger.Log("Could not check mod updates with the installer: " + text);
                        return;
                    }
                    mUpdatesFailed = found.errors != null && found.errors.Count > 0;
                    if (mUpdatesFailed)
                        Logger.Log("Could not check all mod updates: " + string.Join("\n", found.errors.ToArray()));
                    else
                        Params.LastInstallerUpdateCheck = DateTime.Now;
                    mUpdates = found.updates.ToArray();
                    if (!mUpdatesFailed && mUpdates.Length == 0)
                        mUpdatesCurrentUntil = Time.realtimeSinceStartup + 2f;
                    foreach (var u in mUpdates)
                        Logger.Log(!string.IsNullOrEmpty(u.error) ? $"Update of {u.name} failed: {u.error}" : $"Update: {u.name} {u.from} -> {u.to}" + (u.queued ? " (installed at the next start)" : ""));
                }, progress: p => mUpdateProgress = p);
            }

            /// <summary>Checks for a newer NeoUMM release via the installer, falling back to GitHub Releases directly.</summary>
            void CheckRelease()
            {
                if (!Installer.Available)
                {
                    CheckReleaseDirect();
                    return;
                }
                Installer.Ask("--json release", (ok, text) =>
                {
                    var found = ok ? TinyJson.JSONParser.FromJson<FoundRelease>(text) : null;
                    if (found == null || string.IsNullOrEmpty(found.version))
                    {
                        Logger.Log("Could not check for a NeoUMM release with the installer: " + text);
                        CheckReleaseDirect();
                        return;
                    }
                    if (ParseVersion(found.version) > version)
                    {
                        mNewRelease = found.version;
                        mNewReleaseUrl = !string.IsNullOrEmpty(found.url) ? found.url : "https://github.com/modlist-org/NeoUMM/releases/latest";
                        Logger.Log($"NeoUMM {found.version} is out: {mNewReleaseUrl}");
                        if (Params.AutoUpdate && Installer.Available)
                            UpdateNeoUMM();
                    }
                });
            }

            /// <summary>Updates the bundled helper to the latest release, queues the runtime update, and starts a watcher to apply it on exit.</summary>
            void UpdateNeoUMM()
            {
                if (!Installer.Available || mReleaseUpdating || mReleaseQueued)
                    return;
                mReleaseUpdating = true;
                mReleaseFailed = false;
                mReleaseProgress = -1;
                var target = mNewRelease;
                Logger.Log($"Updating NeoUMM to {target}...");
                Installer.Ask("self-update", (ok, text) =>
                {
                    mReleaseProgress = -1;
                    if (!ok)
                    {
                        mReleaseUpdating = false;
                        mReleaseFailed = true;
                        Logger.Error($"NeoUMM self-update failed: {text}");
                        return;
                    }
                    Installer.Ask("runtime", (ok2, text2) =>
                    {
                        mReleaseUpdating = false;
                        if (!ok2)
                        {
                            mReleaseFailed = true;
                            Logger.Error($"NeoUMM runtime update failed: {text2}");
                            return;
                        }
                        mReleaseQueued = true;
                        if (!mPendingWatcherStarted)
                            mPendingWatcherStarted = Installer.StartDetached("apply-pending --wait-close");
                        Logger.Log($"NeoUMM {target} update queued (will apply when the game closes).");
                    });
                }, progress: p => mReleaseProgress = p);
            }

            void CheckReleaseDirect()
            {
                Action<string, string> handle = (json, _) =>
                {
                    if (TryParseGitHubRelease(json, version, out var ver, out var url))
                    {
                        mNewRelease = ver;
                        mNewReleaseUrl = url;
                        Logger.Log($"NeoUMM {ver} is out: {url}");
                    }
                };
#if IL2CPP
                DownloadStringAsync(LatestReleaseApi, handle);
#else
                if (unityVersion < new Version(5, 4))
                    StartCoroutine(DownloadString_5_3(LatestReleaseApi, (json, u) => handle(json, u)));
                else
                    StartCoroutine(DownloadString(LatestReleaseApi, (json, u) => handle(json, u)));
#endif
            }

            // Above the mod list: a newer NeoUMM, what can be updated, or what the next start will install.
            void DrawUpdates()
            {
                var newRelease = mNewRelease;
                var newReleaseUrl = mNewReleaseUrl;
                if (newRelease != null)
                {
                    GUILayout.BeginHorizontal();
                    if (mReleaseQueued)
                    {
                        IconLabel(Icon.Apply, T("updates.neoumm_queued", "version", newRelease), inlineAccent, GUILayout.ExpandWidth(false));
                    }
                    else if (mReleaseUpdating)
                    {
                        UpdateRing(mReleaseProgress, T("updates.neoumm_updating", "version", newRelease));
                    }
                    else if (Installer.Available)
                    {
                        IconLabel(Icon.Update, T("updates.neoumm_available", "version", newRelease), inlineAccent, GUILayout.ExpandWidth(false));
                        GUILayout.FlexibleSpace();
                        if (IconButton(mReleaseFailed ? Icon.Error : Icon.Install, T(mReleaseFailed ? "updates.retry" : "update"), mReleaseFailed ? inlineDanger : chip, GUILayout.ExpandWidth(false)))
                            UpdateNeoUMM();
                    }
                    else
                    {
                        IconLabel(Icon.Update, T("updates.neoumm", "version", newRelease), inlineAccent, GUILayout.ExpandWidth(false));
                        GUILayout.FlexibleSpace();
                        if (!string.IsNullOrEmpty(newReleaseUrl) && IconButton(Icon.External, T("update"), chip, GUILayout.ExpandWidth(false)))
                            Application.OpenURL(newReleaseUrl);
                    }
                    GUILayout.EndHorizontal();
                    GUILayout.Space(Scale(6));
                }
                if (mUpdatesBusy || mUpdatesFailed || mUpdatesCurrentUntil > 0)
                {
                    GUILayout.BeginHorizontal();
                    if (mUpdatesBusy)
                        UpdateRing(mUpdateProgress, T(mUpdateProgress < 0 ? "working" : "update"));
                    else if (mUpdatesFailed)
                    {
                        if (IconButton(Icon.Error, T("updates.retry"), inlineDanger, GUILayout.ExpandWidth(false)))
                            CheckInstallerUpdates(mUpdatesInstall);
                    }
                    else
                        IconLabel(Icon.Apply, T("updates.current"), inlineAccent, GUILayout.ExpandWidth(false));
                    GUILayout.EndHorizontal();
                    GUILayout.Space(Scale(6));
                }
                if (mUpdatesBusy || mUpdates.Length == 0)
                    return;
                var waiting = Array.FindAll(mUpdates, u => !u.queued);
                GUILayout.BeginHorizontal();
                if (waiting.Length == 0)
                {
                    IconLabel(Icon.Apply, Tn("updates.queued", mUpdates.Length), inlineAccent, GUILayout.ExpandWidth(false));
                }
                else
                {
                    var names = string.Join(", ", Array.ConvertAll(waiting, u => $"{u.name} {u.to}"));
                    var failed = Array.Exists(waiting, u => !string.IsNullOrEmpty(u.error));
                    IconLabel(failed ? Icon.Error : Icon.Update, T("updates.list", "mods", names), failed ? inlineDanger : inlineAccent, GUILayout.ExpandWidth(false));
                    GUILayout.FlexibleSpace();
                    if (IconButton(Icon.Install, T(failed ? "updates.retry" : "update_all"), chip, GUILayout.ExpandWidth(false)))
                        CheckInstallerUpdates(true);
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(Scale(6));
            }

            void DrawExplore(int tabId)
            {
                GUILayout.Space(Scale(14));
                if (!Installer.Available)
                {
                    GUILayout.Label(T("explore.need_installer"), muted);
                    return;
                }
                if (mExplore == null && !mExploreBusy)
                    Explore(1);

                var e = Event.current;
                var enter = e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) && GUI.GetNameOfFocusedControl() == "umm explore";
                if (enter)
                    e.Use();
                GUILayout.BeginHorizontal();
                mExploreQuery = SearchField("umm explore", mExploreQuery, T("explore.find"), 0.32f);
                if (enter)
                    Explore(1);
                if (mProviders.Length > 1)
                {
                    GUILayout.BeginHorizontal(segments, GUILayout.ExpandWidth(false));
                    if (GUILayout.Toggle(mExploreProvider.Length == 0, T("explore.all"), segment, GUILayout.ExpandWidth(false)) && mExploreProvider.Length > 0)
                    {
                        mExploreProvider = "";
                        Explore(1);
                    }
                    foreach (var p in mProviders)
                        if (GUILayout.Toggle(p.id == mExploreProvider, p.name, segment, GUILayout.ExpandWidth(false)) && p.id != mExploreProvider)
                        {
                            mExploreProvider = p.id;
                            Explore(1);
                        }
                    GUILayout.EndHorizontal();
                }
                GUILayout.FlexibleSpace();
                if (mExploreBusy)
                    GUILayout.Label(T("loading"), inlineMuted, GUILayout.ExpandWidth(false));
                if (IconButton(Icon.Reload, T("refresh"), chip, GUILayout.ExpandWidth(false)))
                    Explore(1);
                GUILayout.EndHorizontal();
                GUILayout.Space(Scale(6));

                mScrollPosition[tabId].x = 0;
                mScrollPosition[tabId] = GUILayout.BeginScrollView(mScrollPosition[tabId]);
                if (mExploreError != null)
                    GUILayout.Label($"<color={Html(cDanger)}>{mExploreError}</color>", detail, GUILayout.MinWidth(1));
                var mods = mExplore ?? noMods;
                for (var i = 0; i < mods.Length; i++)
                {
                    if (i > 0)
                        GUILayout.Box(GUIContent.none, divider);
                    DrawFound(mods[i]);
                }
                if (mods.Length == 0 && !mExploreBusy && mExploreError == null)
                    GUILayout.Label(T("explore.nothing"), muted);
                GUILayout.EndScrollView();

                if (mExplorePage > 1 || mExploreMore)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.FlexibleSpace();
                    var enabled = GUI.enabled;
                    GUI.enabled = enabled && mExplorePage > 1 && !mExploreBusy;
                    if (IconButton(Icon.Previous, "", page, GUILayout.ExpandWidth(false)))
                        Explore(mExplorePage - 1);
                    GUI.enabled = enabled;
                    // ‹ 1 … 4 5 [6] 7 8 … 12 ›, the installer's; without a page count, only the current page.
                    var last = Math.Max(mExplorePages, mExplorePage);
                    var shown = 0;
                    for (var n = mExplorePages > 0 ? 1 : mExplorePage; n <= last; n++)
                    {
                        if (n != 1 && n != last && Math.Abs(n - mExplorePage) > 2)
                            continue;
                        if (n > shown + 1 && shown > 0)
                            GUILayout.Label("…", inlineMuted, GUILayout.ExpandWidth(false));
                        if (GUILayout.Toggle(n == mExplorePage, n.ToString(), page, GUILayout.ExpandWidth(false)) && n != mExplorePage && !mExploreBusy)
                            Explore(n);
                        shown = n;
                    }
                    GUI.enabled = enabled && (mExploreMore || mExplorePage < last) && !mExploreBusy;
                    if (IconButton(Icon.Next, "", page, GUILayout.ExpandWidth(false)))
                        Explore(mExplorePage + 1);
                    GUI.enabled = enabled;
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();
                }
            }

            // A separate window takes clicks over the details rows and escapes the results scroll view.
            void DrawBranchList()
            {
                var b = mBranchMod.BranchButton;
                var gap = Scale(4);
                var width = Mathf.Min(Screen.width, Mathf.Max(b.width, Scale(224)));
                var rowHeight = Scale(32) + option.margin.top;
                var padding = dropdownList.padding.vertical;
                var count = mBranchMod.branches.Count;
                var height = Mathf.Min(padding + Mathf.Min(count, 8) * rowHeight, Mathf.Max(b.y, Screen.height - b.yMax) - gap);
                mBranchScrollable = padding + count * rowHeight > height;
                var y = b.yMax + gap;
                if (y + height > Screen.height)
                    y = Mathf.Max(0, b.y - gap - height);
                mBranchListDelegate ??= WrapWindow(id =>
                {
                    var mod = mBranchMod;
                    if (mBranchScrollable)
                        mBranchScroll = GUILayout.BeginScrollView(mBranchScroll);
                    foreach (var item in mod.branches)
                    {
                        var selected = item.name == mod.Picked;
                        var label = item.Label;
                        if (GUILayout.Toggle(selected, label, option, GUILayout.Height(Scale(32))) != selected)
                        {
                            mBranches[mod.BranchKey] = item.name;
                            mod.SelectBranch(item.name);
                            if (mInstalls.TryGetValue(mod.slug, out var error) && !string.IsNullOrEmpty(error))
                                mInstalls.Remove(mod.slug);
                            mBranchMod = null;
                        }
                        if (selected && Event.current.type == EventType.Repaint)
                        {
                            var r = GUILayoutUtility.GetLastRect();
                            if (r.width > option.CalcSize(ScratchContent(label)).x + IconSize(option))
                                DrawIcon(Icon.Apply, r.xMax - option.padding.right + IconGap, r.center.y, option, cAccent);
                        }
                    }
                    if (mBranchScrollable)
                        GUILayout.EndScrollView();
                });
                var rect = new Rect(Mathf.Clamp(b.x, 0, Screen.width - width), y, width, height);
                mBranchList = GUILayout.Window(mBranchListId, rect, mBranchListDelegate, "", dropdownList, GUILayout.Width(width), GUILayout.Height(height));
                GUI.BringWindowToFront(mBranchListId);
            }

            // Like the installer, keep the version picker beside the mod name and the action at the right.
#if IL2CPP
            [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
#endif
            void DrawFound(FoundMod mod)
            {
                var slug = mod.slug ?? "";
                var branch = mod.Picked;
                var version = mod.TargetVersion;
                var working = mInstalls.TryGetValue(slug, out var asked) && asked == null;
                var canPick = slug.Length > 0 && !working && asked != "" && !mod.queued;
                GUILayout.BeginHorizontal(row);
                var body = mod.Description;
                GUILayout.BeginHorizontal(GUILayout.ExpandWidth(true));
                var logoRect = new Rect();
                if (!string.IsNullOrEmpty(mod.logo))
                {
                    var size = Scale(40);
                    logoRect = GUILayoutUtility.GetRect(size, size, GUIStyle.none, GUILayout.ExpandWidth(false));
                    GUILayout.Space(Scale(6));
                }
                GUILayout.BeginVertical(GUILayout.ExpandWidth(true));
                GUILayout.BeginHorizontal();
                // A zero minimum tells Unity's wrapping layout to measure the longest word again.
                GUILayout.Label(mod.name, modName, GUILayout.MinWidth(1), GUILayout.ExpandWidth(false));
                if (canPick && mod.branches?.Count > 1)
                {
                    if (DropdownButton(mod.PickerLabel, chip, GUILayout.ExpandWidth(false)))
                    {
                        mBranchMod = mBranchMod == mod ? null : mod;
                        mBranchScroll = Vector2.zero;
                    }
                    if (Event.current.type == EventType.Repaint)
                    {
                        var r = GUILayoutUtility.GetLastRect();
                        var p = GUIUtility.GUIToScreenPoint(r.position);
                        mod.BranchButton = new Rect(p.x, p.y, r.width, r.height);
                    }
                }
                else
                    GUILayout.Label(version ?? "", inlineMuted, GUILayout.MinWidth(1), GUILayout.ExpandWidth(false));
                if (!string.IsNullOrEmpty(mod.author))
                    GUILayout.Label("· " + mod.author, inlineMuted, GUILayout.MinWidth(1), GUILayout.ExpandWidth(false));
                var source = Array.Find(mProviders, p => p.id == mod.provider);
                GUILayout.Label(source != null ? source.name : mod.provider, badge, GUILayout.ExpandWidth(false));
                if (!mod.compatible)
                    IconLabel(Icon.Error, T("explore.wrong_version"), tagDanger, GUILayout.ExpandWidth(false));
                GUILayout.EndHorizontal();
                var summary = !string.IsNullOrEmpty(mod.summary);
                if (summary)
                    GUILayout.Label(mod.summary, detail, GUILayout.MinWidth(1), GUILayout.ExpandWidth(true));
                GUILayout.EndVertical();
                GUILayout.EndHorizontal();
                var infoRect = GUILayoutUtility.GetLastRect();
                if (mod.texture != null && !string.IsNullOrEmpty(mod.logo))
                {
                    logoRect.y = Mathf.Round(infoRect.center.y - logoRect.height / 2);
                    GUI.Label(logoRect, new GUIContent("", mod.texture, ""), GUIStyle.none);
                }
                if (!string.IsNullOrEmpty(body) && mDetailsWindow?.Opened != true && GUI.Button(infoRect, GUIContent.none, GUIStyle.none))
                {
                    mDetailsMod = mod;
                    mDetailsWindow ??= new Window_GUI(_ => GUILayout.Label(mDetailsMod.Description, exploreDescription, GUILayout.MinWidth(1), GUILayout.ExpandWidth(true)),
                        () => mDetailsMod = null, null, 0x4E554D44)
                    {
                        header = DrawDetailsHeader
                    };
                    mDetailsWindow.Params.Width = Scale(720);
                    mDetailsWindow.Params.Height = Scale(500);
                    mDetailsWindow.Opened = true;
                }

                // Beside the middle of the two lines. Not flexible space: that would stretch the rows of a short list
                // over the whole scroll view.
                GUILayout.BeginVertical(fit);
                if (summary)
                    GUILayout.Space(Scale(10));
                GUILayout.BeginHorizontal(fit);

                // Empty when it isn't installed.
                var installed = string.IsNullOrEmpty(mod.installed) ? null : mod.installed;
                var current = installed != null && branch == mod.branch && (string.IsNullOrEmpty(version) || string.Equals(installed, version, StringComparison.OrdinalIgnoreCase));
                if (working)
                    UpdateRing(mInstallProgress.TryGetValue(slug, out var percent) ? percent : -1, T("working"));
                else if (asked == "" || mod.queued)
                    IconLabel(Icon.Update, T("explore.next_start"), inlineAccent, GUILayout.ExpandWidth(false));
                else if (!string.IsNullOrEmpty(asked))
                    IconLabel(Icon.Error, T("explore.failed"), inlineDanger, GUILayout.ExpandWidth(false));
                else if (current)
                    IconLabel(Icon.Apply, T("installed"), inlineMuted, GUILayout.ExpandWidth(false));
                if (canPick && mod.compatible && !current
                    && IconButton(installed == null ? Icon.Install : Icon.Update, T(installed == null ? "install" : branch != mod.branch ? "branch.switch" : "update"), chipPrimary, GUILayout.ExpandWidth(false)))
                    Install(mod, branch);
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
                GUILayout.EndHorizontal();
            }
        }
    }
}
