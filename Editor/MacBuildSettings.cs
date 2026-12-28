using UnityEditor;

namespace TrueBase.Editor.MacBuild
{
    internal enum MacBuildPlatform
    {
        Ios,
        Android,
    }

    internal enum MacBuildStore
    {
        Google,
        OneStore,
    }

    internal enum MacBuildFormat
    {
        Aab,
        Apk,
    }

    /// <summary>
    /// 맥 접속 값과 마지막 선택. 브랜치만 빼고 EditorPrefs(이 PC 전체, 프로젝트 공통)에 둔다.
    /// 주소·계정·명령은 콘솔에서 받은 값(<see cref="MacBuildRemote"/>)의 사본이라, 콘솔에 닿지 않아도 지난번 값으로 빌드한다.
    /// </summary>
    internal static class MacBuildSettings
    {
        // 0.11.11 에서 넣은 접속 값을 그대로 읽게 접두어는 바꾸지 않는다.
        private const string Prefix = "TrueBase.IosBuild.";

        public const string DefaultRemoteCommand = "~/Project/BuildOut/bin/build.sh";

        public static string Host
        {
            get => EditorPrefs.GetString(Prefix + "Host", "");
            set => EditorPrefs.SetString(Prefix + "Host", (value ?? "").Trim());
        }

        public static string User
        {
            get => EditorPrefs.GetString(Prefix + "User", "");
            set => EditorPrefs.SetString(Prefix + "User", (value ?? "").Trim());
        }

        public static string RemoteCommand
        {
            get => EditorPrefs.GetString(Prefix + "RemoteCommand", DefaultRemoteCommand);
            set => EditorPrefs.SetString(Prefix + "RemoteCommand", string.IsNullOrWhiteSpace(value) ? DefaultRemoteCommand : value.Trim());
        }

        public static MacBuildPlatform Platform
        {
            get => (MacBuildPlatform)EditorPrefs.GetInt(Prefix + "Platform", 0);
            set => EditorPrefs.SetInt(Prefix + "Platform", (int)value);
        }

        public static MacBuildStore Store
        {
            get => (MacBuildStore)EditorPrefs.GetInt(Prefix + "Store", 0);
            set => EditorPrefs.SetInt(Prefix + "Store", (int)value);
        }

        public static MacBuildFormat Format
        {
            get => (MacBuildFormat)EditorPrefs.GetInt(Prefix + "Format", 0);
            set => EditorPrefs.SetInt(Prefix + "Format", (int)value);
        }

        /// <summary>지금 플랫폼의 업로드 여부. 플랫폼마다 따로 둔다 — TestFlight 를 켜 둔 채 Android 로 바꿔도 구글 플레이에 올리지 않게.</summary>
        public static bool Upload
        {
            get
            {
                if (Platform == MacBuildPlatform.Ios)
                    return EditorPrefs.GetBool(Prefix + "Upload", true);
                // 0.1.5 까지는 값이 하나였고 apk 는 켜져 있어도 올리지 않았다. 처음 읽을 때 한 번 옮긴다.
                if (!EditorPrefs.HasKey(Prefix + "UploadAndroid"))
                    EditorPrefs.SetBool(Prefix + "UploadAndroid", Format == MacBuildFormat.Aab && EditorPrefs.GetBool(Prefix + "Upload", true));
                return EditorPrefs.GetBool(Prefix + "UploadAndroid");
            }
            set => EditorPrefs.SetBool(Prefix + (Platform == MacBuildPlatform.Ios ? "Upload" : "UploadAndroid"), value);
        }

        /// <summary>없어진 「SSH 키 파일」 칸의 값 가운데 파일 경로가 아닌 것을 지운다 — 그 칸에 토큰을 잘못 넣은 PC 가 있다.</summary>
        public static void ForgetMisplacedToken()
        {
            var value = EditorPrefs.GetString(Prefix + "KeyFile", "");
            if (value.Length > 0 && !System.IO.File.Exists(value))
                EditorPrefs.DeleteKey(Prefix + "KeyFile");
        }

        /// <summary>빌드할 깃허브 브랜치. 비우면 이 PC 에서 작업 중인 브랜치. 프로젝트마다 따로, 이 PC 에만 둔다(UserSettings).</summary>
        public static string Branch
        {
            get => EditorUserSettings.GetConfigValue("TrueBase.MacBuild.Branch") ?? "";
            set => EditorUserSettings.SetConfigValue("TrueBase.MacBuild.Branch", value ?? "");
        }

        public static bool IsConfigured => Host.Length > 0 && User.Length > 0;

        public static string Target => User + "@" + Host;
    }
}
