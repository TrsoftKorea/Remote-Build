using System;
using UnityEditor;

namespace TrueBase.Editor.MacBuild
{
    /// <summary>맥 연결 상태. 빌드 창과 설정 창이 함께 본다. 다시 컴파일해도 확인 결과를 지킨다.</summary>
    internal sealed class MacBuildStatus : ScriptableSingleton<MacBuildStatus>
    {
        private const double RecheckSeconds = 600;

        [UnityEngine.SerializeField] private string _fetchError;
        [UnityEngine.SerializeField] private string _checkMessage;
        [UnityEngine.SerializeField] private double _checkedAt;
        [UnityEngine.SerializeField] private bool _ok;
        // 확인 중 표시는 컴파일로 확인이 끊기면 남지 않아야 한다.
        [NonSerialized] private bool _checking;

        /// <summary>확인을 시작했거나 끝냈다.</summary>
        public static event Action Changed;

        public static bool Ok => instance._ok;
        public static bool Checking => instance._checking;
        /// <summary>콘솔에서 연결 값을 받지 못한 까닭.</summary>
        public static string FetchError => instance._fetchError;
        /// <summary>맥에 접속하지 못한 까닭.</summary>
        public static string CheckMessage => instance._checkMessage;

        // 빌드하는 동안 연 창은 끝날 때까지 확인하지 않는다(Check).
        private static bool NotChecked => !Ok && string.IsNullOrEmpty(CheckMessage) && string.IsNullOrEmpty(FetchError);

        public static (string Text, MacBuildTone Tone) State()
        {
            if (Checking)
                return ("확인 중…", MacBuildTone.Neutral);
            if (!MacBuildSettings.IsConfigured)
                return (MacBuildRemote.HasToken ? "연결 값 없음" : "토큰 없음", MacBuildTone.Warning);
            if (NotChecked)
                return (MacBuildJob.Current?.Running ?? false ? "빌드 중" : "확인 전", MacBuildTone.Neutral);
            if (!Ok)
                return ("연결 안 됨", MacBuildTone.Error);
            if (!MacBuildRemote.HasToken)
                return ("연결됨, 토큰 없음", MacBuildTone.Warning);
            return string.IsNullOrEmpty(FetchError)
                ? ("연결됨", MacBuildTone.Good)
                : ("연결됨, 지난번에 받은 값", MacBuildTone.Warning);
        }

        // 창을 오래 열어 둔 사이 콘솔에서 맥 주소를 바꿨을 수 있다. 컴파일마다 다시 묻지는 않는다.
        public static void CheckIfStale()
        {
            var now = EditorApplication.timeSinceStartup;
            if (NotChecked || now < instance._checkedAt || now - instance._checkedAt > RecheckSeconds)
                instance.Check();
        }

        public static void CheckNow() => instance.Check();

        /// <summary>콘솔에서 맥 연결 값을 받고, 그 값으로 접속되는지 본다.</summary>
        private async void Check()
        {
            // 도는 빌드의 취소는 지금 값의 맥으로 간다 — 도는 동안에는 값을 바꾸지 않는다.
            if (_checking || (MacBuildJob.Current?.Running ?? false))
                return;

            _checking = true;
            _checkedAt = EditorApplication.timeSinceStartup;
            // 지난 결과를 모두 비운다. 남겨 두면 확인하는 사이 다시 컴파일됐을 때 이미 확인한 것으로 보인다.
            _ok = false;
            _checkMessage = null;
            _fetchError = null;
            MacBuildKeysSection.Reload();
            Changed?.Invoke();
            try
            {
                _fetchError = await MacBuildRemote.RefreshAsync();
                if (MacBuildSettings.IsConfigured)
                    (_ok, _checkMessage) = await MacBuildConnection.CheckAsync();
            }
            catch (Exception e)
            {
                _ok = false;
                _checkMessage = e.Message;
            }
            finally
            {
                _checking = false;
                Changed?.Invoke();
            }
        }
    }
}
