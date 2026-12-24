using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace TrueBase.Editor.MacBuild
{
    /// <summary>
    /// <c>TrueSoft &gt; Remote Build</c> 의 「빌드」와 「설정」 — 깃허브에 올린 커밋 번호를 맥에 보내 맥이 빌드·업로드한다.
    /// 맥 접속 값은 운영 콘솔에서 저절로 받는다. PC 마다 할 일은 원격 빌드 토큰 넣기와 「이 PC 등록」 한 번이다.
    /// 빌드할 때마다 쓰는 것은 「빌드」, 처음 한 번 넣는 것은 「설정」 탭에 둔다.
    /// </summary>
    internal sealed class MacBuildWindow : EditorWindow
    {
        private const int ShownLines = 300;
        private const int ShownChars = 12000;
        private const double RecheckSeconds = 600;
        private const int BuildTab = 0;
        private const int SettingsTab = 1;

        private static readonly string[] TabNames = { "빌드", "설정" };
        private static readonly string[] PlatformNames = { "iOS", "Android" };
        private static readonly string[] StoreNames = { "구글 플레이", "원스토어" };
        private static readonly string[] FormatNames = { "aab", "apk" };

        [SerializeField] private int _tab;
        [SerializeField] private bool _showMac;
        [SerializeField] private bool _showMacDetail;
        // 다시 컴파일해도 확인 결과를 지킨다. 확인 중 표시는 컴파일로 확인이 끊기면 남지 않아야 한다.
        [SerializeField] private string _fetchError;
        [SerializeField] private string _checkMessage;
        [SerializeField] private double _checkedAt;
        [SerializeField] private bool _checkOk;
        [NonSerialized] private bool _checking;
        [NonSerialized] private bool _loadingBranches;
        private List<string> _branches = new List<string>();
        private string _currentBranch = "";
        private string _branchError;
        [NonSerialized] private double _branchesAt = double.MinValue;
        [NonSerialized] private bool _wasActive = true;
        private Vector2 _settingsScroll;
        private Vector2 _scroll;
        private bool _follow = true;
        private Rect _logRect;
        private int _seenVersion = -1;
        private string _logText = "";
        private MacBuildJob _logJob;
        private double _nextRepaint;

        [MenuItem("TrueSoft/Remote Build/빌드", priority = 0)]
        public static void OpenBuild()
        {
            var window = Open();
            // 맥 연결 전이면 빌드할 수 없다 — 설정 탭을 보인다.
            if (MacBuildSettings.IsConfigured)
                window._tab = BuildTab;
            else
                window.ShowMacSettings();
        }

        [MenuItem("TrueSoft/Remote Build/설정", priority = 1)]
        public static void OpenSettings() => Open()._tab = SettingsTab;

        private static MacBuildWindow Open()
        {
            var window = GetWindow<MacBuildWindow>("Remote Build");
            window.minSize = new Vector2(420, 480);
            return window;
        }

        private void OnEnable()
        {
            if (!MacBuildSettings.IsConfigured)
                ShowMacSettings();
            CheckIfStale();
            LoadBranchesIfStale();
            ReadCurrentBranch();
        }

        private void OnFocus()
        {
            CheckIfStale();
            LoadBranchesIfStale();
            ReadCurrentBranch();
        }

        private void LoadBranchesIfStale()
        {
            var now = EditorApplication.timeSinceStartup;
            if (now - _branchesAt > RecheckSeconds)
                LoadBranches();
        }

        // 창을 오래 열어 둔 사이 콘솔에서 맥 주소를 바꿨을 수 있다. 컴파일마다 다시 묻지는 않는다.
        private void CheckIfStale()
        {
            var now = EditorApplication.timeSinceStartup;
            if (NotChecked || now < _checkedAt || now - _checkedAt > RecheckSeconds)
                Check();
        }

        // 빌드하는 동안 연 창은 끝날 때까지 확인하지 않는다(Check).
        private bool NotChecked => !_checkOk && string.IsNullOrEmpty(_checkMessage) && string.IsNullOrEmpty(_fetchError);

        private void Update()
        {
            // 유니티 밖에서 브랜치를 바꾸고 돌아왔을 수 있다.
            var active = UnityEditorInternal.InternalEditorUtility.isApplicationActive;
            if (active && !_wasActive)
                ReadCurrentBranch();
            _wasActive = active;

            var job = MacBuildJob.Current;
            if (job != null && job.Version != _seenVersion)
            {
                _seenVersion = job.Version;
                RebuildLogText(job);
                if (!job.Running && NotChecked)
                    Check();
                Repaint();
            }
            else if ((_checking || (job != null && job.Running)) && EditorApplication.timeSinceStartup >= _nextRepaint)
            {
                // 도는 표시와 걸린 시간. 너무 자주 그리지 않는다.
                _nextRepaint = EditorApplication.timeSinceStartup + 0.1;
                Repaint();
            }
        }

        private void ShowMacSettings()
        {
            _tab = SettingsTab;
            _showMac = true;
        }

        private void OnGUI()
        {
            EditorGUIUtility.labelWidth = MacBuildUi.LabelWidth;
            var job = MacBuildJob.Current;
            var running = job != null && job.Running;

            var tab = GUILayout.Toolbar(_tab, TabNames, EditorStyles.toolbarButton);
            if (tab != _tab)
            {
                _tab = tab;
                GUI.FocusControl(null);
            }

            if (_tab == BuildTab)
            {
                using (MacBuildUi.PageScope(GUILayout.ExpandHeight(true)))
                {
                    DrawConnection();
                    DrawBuild(job, running);
                    if (job != null)
                        DrawLog(job);
                }
                return;
            }

            _settingsScroll = EditorGUILayout.BeginScrollView(_settingsScroll);
            using (MacBuildUi.PageScope())
            {
                if (running)
                {
                    MacBuildUi.Message("빌드하는 동안에는 바꿀 수 없습니다.", MacBuildTone.Warning);
                    MacBuildUi.Gap();
                }
                using (new EditorGUI.DisabledScope(running))
                using (MacBuildUi.Card())
                    DrawMac();
                MacBuildProjectSection.Draw(running);
            }
            EditorGUILayout.EndScrollView();
        }

        // ── 맥 연결 ──

        private (string Text, MacBuildTone Tone) ConnectionState()
        {
            if (_checking)
                return ("확인 중…", MacBuildTone.Neutral);
            if (!MacBuildSettings.IsConfigured)
                return (MacBuildRemote.HasToken ? "연결 값 없음" : "토큰 없음", MacBuildTone.Warning);
            if (NotChecked)
                return (MacBuildJob.Current?.Running ?? false ? "빌드 중" : "확인 전", MacBuildTone.Neutral);
            if (!_checkOk)
                return ("연결 안 됨", MacBuildTone.Error);
            if (!MacBuildRemote.HasToken)
                return ("연결됨, 토큰 없음", MacBuildTone.Warning);
            return string.IsNullOrEmpty(_fetchError)
                ? ("연결됨", MacBuildTone.Good)
                : ("연결됨, 지난번에 받은 값", MacBuildTone.Warning);
        }

        // 빌드 탭에는 상태 한 줄만 둔다. 할 일이 있을 때만 설정으로 가는 버튼이 보인다.
        private void DrawConnection()
        {
            var (text, tone) = ConnectionState();
            using (new EditorGUILayout.HorizontalScope())
            {
                MacBuildUi.StatusLabel("맥 " + text, tone, _checking);
                if ((tone == MacBuildTone.Warning || tone == MacBuildTone.Error) && MacBuildUi.Button("설정 열기"))
                {
                    ShowMacSettings();
                    GUIUtility.ExitGUI();
                }
            }
            MacBuildUi.Gap();
            MacBuildUi.Gap();
        }

        private void DrawMac()
        {
            var (state, tone) = ConnectionState();
            _showMac = MacBuildUi.CardHeader("맥 연결", _showMac, state, tone);
            if (!_showMac)
                return;

            EditorGUI.BeginChangeCheck();
            var token = EditorGUILayout.PasswordField("원격 빌드 토큰", MacBuildRemote.Token);
            if (EditorGUI.EndChangeCheck())
                MacBuildRemote.Token = token;
            EditorHint.Draw("운영 콘솔 설정 › 서비스 연결 › 원격 빌드에서 발급한 토큰");
            MacBuildUi.Gap();

            var key = MacBuildSettings.KeyFile;
            var keyValid = key.Length == 0 || File.Exists(key);
            // 틀린 값은 접힌 채로 숨지 않게 한다.
            _showMacDetail = EditorGUILayout.Foldout(_showMacDetail || !keyValid, "자세히", true);
            if (_showMacDetail)
            {
                MacBuildUi.Gap();
                if (MacBuildSettings.IsConfigured)
                {
                    EditorGUILayout.LabelField("주소", MacBuildSettings.Host);
                    EditorGUILayout.LabelField("계정", MacBuildSettings.User);
                    EditorGUILayout.LabelField("원격 빌드 명령", MacBuildSettings.RemoteCommand);
                    MacBuildUi.Gap();
                }

                MacBuildUi.FileField("SSH 키 파일", ref key, "");
                if (key != MacBuildSettings.KeyFile)
                {
                    MacBuildSettings.KeyFile = key;
                    _checkOk = false;
                    _checkMessage = "SSH 키 파일을 바꿨습니다. 「다시 확인」을 누르세요.";
                }
                MacBuildUi.FieldNote(keyValid, "비우면 이 PC 의 기본 키. 다른 키를 쓸 때만 그 파일 경로",
                    MacBuildRemote.LooksLikeToken(key) ? "원격 빌드 토큰입니다. 위의 원격 빌드 토큰 칸에 넣고 이 칸은 비우세요" : "이 경로에 파일이 없습니다");
            }

            if (!string.IsNullOrEmpty(_fetchError) && MacBuildRemote.HasToken)
                MacBuildUi.Message(MacBuildSettings.IsConfigured ? _fetchError + "\n지난번에 받은 값을 씁니다." : _fetchError, MacBuildTone.Warning);
            if (!string.IsNullOrEmpty(_checkMessage) && !_checkOk)
                MacBuildUi.Message(_checkMessage, MacBuildTone.Error);

            MacBuildUi.Gap();
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                if (MacBuildUi.Button("이 PC 등록", MacBuildSettings.IsConfigured))
                {
                    MacBuildConnection.RegisterThisPc();
                    GUIUtility.ExitGUI();
                }
                if (MacBuildUi.Button("다시 확인", !_checking))
                    Check();
            }
        }

        /// <summary>콘솔에서 맥 연결 값을 받고, 그 값으로 접속되는지 본다.</summary>
        private async void Check()
        {
            // 도는 빌드의 취소는 지금 값의 맥으로 간다 — 도는 동안에는 값을 바꾸지 않는다.
            if (_checking || (MacBuildJob.Current?.Running ?? false))
                return;

            _checking = true;
            _checkedAt = EditorApplication.timeSinceStartup;
            _checkOk = false;
            _checkMessage = null;
            var firstTime = !MacBuildSettings.IsConfigured;
            try
            {
                _fetchError = await MacBuildRemote.RefreshAsync();
                if (MacBuildSettings.IsConfigured)
                    (_checkOk, _checkMessage) = await MacBuildConnection.CheckAsync();
            }
            catch (Exception e)
            {
                _checkOk = false;
                _checkMessage = e.Message;
            }
            finally
            {
                _checking = false;
                if (!_checkOk)
                    _showMac = true;
                else if (firstTime)
                    _tab = BuildTab;
                // 확인하는 사이 창이 닫혔을 수 있다.
                if (this != null)
                    Repaint();
            }
        }

        // ── 빌드 ──

        private void DrawBuild(MacBuildJob job, bool running)
        {
            using (MacBuildUi.Card())
            {
                using (new EditorGUI.DisabledScope(running))
                    DrawOptions();
                MacBuildUi.Separator();
                if (running)
                    DrawRunning(job);
                else
                    DrawStart();
            }

            if (job != null && !running)
                DrawResult(job);
        }

        /// <summary>이 PC 의 현재 브랜치를 읽는다. 통신하지 않는다.</summary>
        private async void ReadCurrentBranch()
        {
            try
            {
                var branch = await MacBuildSource.CurrentBranchAsync(MacBuildJob.ProjectRoot, CancellationToken.None);
                if (this == null || branch == _currentBranch)
                    return;
                _currentBranch = branch;
                Repaint();
            }
            catch (Exception)
            {
                // 깃이 없으면 브랜치 목록을 받을 때 까닭을 보인다.
            }
        }

        /// <summary>깃허브의 브랜치 목록을 받는다.</summary>
        private async void LoadBranches()
        {
            if (_loadingBranches)
                return;
            _loadingBranches = true;
            _branchesAt = EditorApplication.timeSinceStartup;
            _branchError = null;
            try
            {
                _branches = await MacBuildSource.RemoteBranchesAsync(MacBuildJob.ProjectRoot, CancellationToken.None);
            }
            catch (Exception e)
            {
                _branchError = e.Message;
            }
            finally
            {
                _loadingBranches = false;
                if (this != null)
                    Repaint();
            }
        }

        private string CurrentCommitName => string.IsNullOrEmpty(_currentBranch) ? "현재 커밋" : $"현재 커밋 ({_currentBranch})";

        private void DrawBranch()
        {
            var branch = MacBuildSettings.Branch;
            if (MacBuildUi.Dropdown("브랜치", branch.Length == 0 ? CurrentCommitName : branch, out var field))
            {
                var menu = new GenericMenu();
                menu.AddItem(new GUIContent(MenuText(CurrentCommitName)), branch.Length == 0, () => MacBuildSettings.Branch = "");
                menu.AddSeparator("");
                foreach (var name in _branches)
                    menu.AddItem(new GUIContent(MenuText(name)), name == branch, () => MacBuildSettings.Branch = name);
                if (_branches.Count > 0)
                    menu.AddSeparator("");
                if (_loadingBranches)
                    menu.AddDisabledItem(new GUIContent("목록 받는 중"));
                else
                    menu.AddItem(new GUIContent("목록 새로 받기"), false, LoadBranches);
                menu.DropDown(field);
            }

            if (!string.IsNullOrEmpty(_branchError))
                MacBuildUi.Message(_branchError, MacBuildTone.Error);
            else if (branch.Length > 0 && _branches.Count > 0 && !_branches.Contains(branch))
                MacBuildUi.Message("깃허브에 없는 브랜치입니다. 다시 고르세요.", MacBuildTone.Error);
            else
                return;
            MacBuildUi.Gap();
        }

        // 메뉴는 / 를 하위 메뉴로 나눈다. 브랜치 이름이 그대로 보이게 닮은 글자로 바꿔 보인다.
        private static string MenuText(string name) => name.Replace('/', '\u2215');

        private void DrawOptions()
        {
            DrawBranch();
            var platform = (MacBuildPlatform)MacBuildUi.Choice("플랫폼", (int)MacBuildSettings.Platform, PlatformNames);
            if (platform != MacBuildSettings.Platform)
                MacBuildSettings.Platform = platform;

            var target = "TestFlight";
            if (platform == MacBuildPlatform.Android)
            {
                var store = (MacBuildStore)MacBuildUi.Choice("스토어", (int)MacBuildSettings.Store, StoreNames);
                if (store != MacBuildSettings.Store)
                    MacBuildSettings.Store = store;
                var format = (MacBuildFormat)MacBuildUi.Choice("파일 형식", (int)MacBuildSettings.Format, FormatNames);
                if (format != MacBuildSettings.Format)
                    MacBuildSettings.Format = format;
                target = "구글 플레이 내부 테스트";
            }

            if (!Uploadable)
            {
                EditorGUILayout.LabelField("업로드", "파일만 만듭니다");
                return;
            }
            var rect = EditorGUI.PrefixLabel(EditorGUILayout.GetControlRect(), new GUIContent("업로드"));
            var upload = EditorGUI.ToggleLeft(rect, target, MacBuildSettings.Upload);
            if (upload != MacBuildSettings.Upload)
                MacBuildSettings.Upload = upload;
        }

        // 맥 명령이 올릴 수 있는 것은 TestFlight 와 구글 플레이 aab 뿐이다.
        private static bool Uploadable =>
            MacBuildSettings.Platform == MacBuildPlatform.Ios ||
            (MacBuildSettings.Store == MacBuildStore.Google && MacBuildSettings.Format == MacBuildFormat.Aab);

        private void DrawStart()
        {
            // 확인 중에 시작하면 빌드가 도는 사이 맥 주소가 바뀔 수 있다.
            if (!MacBuildUi.PrimaryButton("빌드 시작", !_checking && MacBuildSettings.IsConfigured))
                return;

            var options = new MacBuildOptions
            {
                Platform = MacBuildSettings.Platform,
                Store = MacBuildSettings.Store,
                Format = MacBuildSettings.Format,
                Upload = Uploadable && MacBuildSettings.Upload,
                Branch = MacBuildSettings.Branch,
            };
            if (MacBuildJob.Start(options))
                _follow = true;
            GUIUtility.ExitGUI();
        }

        private static void DrawRunning(MacBuildJob job)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                MacBuildUi.StatusLabel(job.Stage, MacBuildTone.Neutral, true);
                DrawElapsed(job);
                if (MacBuildUi.Button("취소"))
                    job.Cancel();
            }
            DrawSource(job);
        }

        private static void DrawResult(MacBuildJob job)
        {
            using (MacBuildUi.Card())
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (job.Succeeded)
                        MacBuildUi.StatusLabel("빌드 끝남", MacBuildTone.Good);
                    else if (job.Canceled)
                        MacBuildUi.StatusLabel("취소됨", MacBuildTone.Neutral);
                    else
                        MacBuildUi.StatusLabel("빌드 실패", MacBuildTone.Error);
                    DrawElapsed(job);
                }
                if (job.Succeeded)
                    MacBuildUi.Message(job.Result);
                else if (!job.Canceled)
                    MacBuildUi.Message(job.Error, MacBuildTone.Error);
                DrawSource(job);
            }
        }

        private static void DrawElapsed(MacBuildJob job)
        {
            var time = job.Elapsed;
            var text = time.TotalHours >= 1
                ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
                : $"{time.Minutes}:{time.Seconds:00}";
            GUILayout.Label(text, GUILayout.Height(22), GUILayout.ExpandWidth(false));
        }

        // 어느 커밋이 빌드됐는지, 무엇이 빠졌는지.
        private static void DrawSource(MacBuildJob job)
        {
            var source = job.Source;
            if (source == null)
                return;
            MacBuildUi.Gap();
            MacBuildUi.Message(source.Label);
            MacBuildUi.Message(source.Excluded, MacBuildTone.Warning);
        }

        // ── 로그 ──

        private void DrawLog(MacBuildJob job)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                MacBuildUi.Heading("로그");
                GUILayout.FlexibleSpace();
                if (!_follow && MacBuildUi.Button("최근 줄로"))
                {
                    _follow = true;
                    _scroll.y = float.MaxValue;
                }
                if (!string.IsNullOrEmpty(job.LogPath) && MacBuildUi.Button("로그 폴더 열기"))
                    EditorUtility.RevealInFinder(job.LogPath);
            }

            if (job != _logJob)
                RebuildLogText(job);

            // 사용자가 휠로 올려 읽기 시작하면 맨 아래 따라가기를 멈춘다.
            var e = Event.current;
            if (e.type == EventType.ScrollWheel && _logRect.Contains(e.mousePosition) && e.delta.y < 0)
                _follow = false;

            _scroll = EditorGUILayout.BeginScrollView(_scroll, EditorStyles.helpBox, GUILayout.ExpandHeight(true));
            GUILayout.Label(_logText, MacBuildUi.Log);
            EditorGUILayout.EndScrollView();
            if (e.type == EventType.Repaint)
                _logRect = GUILayoutUtility.GetLastRect();

            if (_follow && job.Running)
                _scroll.y = float.MaxValue;
        }

        // 화면 글은 줄 수와 글자 수를 함께 자른다. IMGUI 글자 하나가 너무 길면 끝이 잘려 최근 줄이 안 보인다.
        private void RebuildLogText(MacBuildJob job)
        {
            _logJob = job;
            var lines = job.Lines;
            var text = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - ShownLines)));
            if (text.Length > ShownChars)
            {
                var cut = text.IndexOf('\n', text.Length - ShownChars);
                text = cut >= 0 ? text.Substring(cut + 1) : text.Substring(text.Length - ShownChars);
            }
            _logText = text;
        }
    }
}
