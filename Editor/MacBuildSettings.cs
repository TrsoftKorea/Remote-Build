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

        /// <summary>비우면 ssh 기본 키(~/.ssh/id_ed25519 등)를 쓴다.</summary>
        public static string KeyFile
        {
            get => EditorPrefs.GetString(Prefix + "KeyFile", "");
            set => EditorPrefs.SetString(Prefix + "KeyFile", (value ?? "").Trim());
        }

        /// <summary>ssh 에 넘길 키 파일. 이 칸에 토큰을 잘못 넣으면 ssh 가 그 글자를 경고로 찍어 빌드 로그에 남으므로 없는 것으로 본다.</summary>
        public static string SshKeyFile => MacBuildRemote.LooksLikeToken(KeyFile) ? "" : KeyFile;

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

        public static bool Upload
        {
            get => EditorPrefs.GetBool(Prefix + "Upload", true);
            set => EditorPrefs.SetBool(Prefix + "Upload", value);
        }

        /// <summary>빌드할 깃허브 브랜치. 비우면 현재 커밋. 프로젝트마다 따로, 이 PC 에만 둔다(UserSettings).</summary>
        public static string Branch
        {
            get => EditorUserSettings.GetConfigValue("TrueBase.MacBuild.Branch") ?? "";
            set => EditorUserSettings.SetConfigValue("TrueBase.MacBuild.Branch", value ?? "");
        }

        public static bool IsConfigured => Host.Length > 0 && User.Length > 0;

        public static string Target => User + "@" + Host;
    }
}
