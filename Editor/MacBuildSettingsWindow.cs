using UnityEditor;
using UnityEngine;

namespace TrueBase.Editor.MacBuild
{
    /// <summary>
    /// <c>TrueSoft &gt; TrueBase &gt; 원격 빌드 설정</c> — 처음 한 번 넣거나 가끔 바꾸는 것. 맥 접속 값은 운영 콘솔에서 저절로 받고,
    /// PC 마다 할 일은 원격 빌드 토큰 넣기와 「이 PC 등록」 한 번이다. 빌드할 때마다 쓰는 것은 <see cref="MacBuildWindow"/>.
    /// </summary>
    internal sealed class MacBuildSettingsWindow : EditorWindow
    {
        [SerializeField] private bool _showMac;
        private Vector2 _scroll;
        private bool _wasRunning;
        private double _nextRepaint;

        [MenuItem("TrueSoft/TrueBase/원격 빌드 설정", priority = MacBuildWindow.MenuPriority + 1)]
        public static void Open()
        {
            GetWindow<MacBuildSettingsWindow>().minSize = new Vector2(420, 360);
            MacBuildStatus.CheckNow();
        }

        private static bool Running => MacBuildJob.Current?.Running ?? false;

        private void OnEnable()
        {
            titleContent = new GUIContent("원격 빌드 설정");
            MacBuildSettings.ForgetMisplacedToken();
            MacBuildStatus.Changed += OnStatusChanged;
            MacBuildStatus.CheckIfStale();
            OnStatusChanged();
        }

        private void OnDisable() => MacBuildStatus.Changed -= OnStatusChanged;

        private void OnFocus() => MacBuildStatus.CheckIfStale();

        private void OnStatusChanged()
        {
            // 할 일이 있으면 맥 연결 카드를 펼쳐 둔다.
            if (!MacBuildSettings.IsConfigured || !string.IsNullOrEmpty(MacBuildStatus.CheckMessage))
                _showMac = true;
            Repaint();
        }

        private void Update()
        {
            if (Running != _wasRunning)
            {
                _wasRunning = Running;
                if (!_wasRunning)
                    MacBuildStatus.CheckIfStale();
                Repaint();
            }
            else if (MacBuildStatus.Checking && EditorApplication.timeSinceStartup >= _nextRepaint)
            {
                _nextRepaint = EditorApplication.timeSinceStartup + 0.1;
                Repaint();
            }
        }

        private void OnGUI()
        {
            EditorGUIUtility.labelWidth = MacBuildUi.LabelWidth;
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            using (MacBuildUi.PageScope())
            {
                if (Running)
                {
                    MacBuildUi.Message("빌드하는 동안에는 바꿀 수 없습니다.", MacBuildTone.Warning);
                    MacBuildUi.Gap();
                }
                using (new EditorGUI.DisabledScope(Running))
                {
                    using (MacBuildUi.Card())
                        DrawMac();
                    MacBuildKeysSection.Draw(MacBuildStatus.Ok && !MacBuildStatus.Checking);
                    using (MacBuildUi.Card())
                        MacBuildProjectSection.Draw();
                }
            }
            EditorGUILayout.EndScrollView();
        }

        private void DrawMac()
        {
            var (state, tone) = MacBuildStatus.State();
            _showMac = MacBuildUi.CardHeader("맥 연결", _showMac, state, tone);
            if (!_showMac)
                return;

            EditorGUI.BeginChangeCheck();
            var token = EditorGUILayout.PasswordField("원격 빌드 토큰", MacBuildRemote.Token);
            if (EditorGUI.EndChangeCheck())
                MacBuildRemote.Token = token;
            EditorHint.Draw("운영 콘솔 설정 › 서비스 연결 › 원격 빌드에서 발급한 토큰");

            var fetchError = MacBuildStatus.FetchError;
            if (!string.IsNullOrEmpty(fetchError) && MacBuildRemote.HasToken)
                MacBuildUi.Message(MacBuildSettings.IsConfigured ? fetchError + "\n지난번에 받은 값을 씁니다." : fetchError, MacBuildTone.Warning);
            if (!string.IsNullOrEmpty(MacBuildStatus.CheckMessage) && !MacBuildStatus.Ok)
                MacBuildUi.Message(MacBuildStatus.CheckMessage, MacBuildTone.Error);

            MacBuildUi.Gap();
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                if (MacBuildUi.Button("이 PC 등록", MacBuildSettings.IsConfigured))
                {
                    MacBuildConnection.RegisterThisPc();
                    GUIUtility.ExitGUI();
                }
                if (MacBuildUi.Button("다시 확인", !MacBuildStatus.Checking))
                    MacBuildStatus.CheckNow();
            }
        }
    }
}
