using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditorInternal;

namespace TrueBase.Editor.MacBuild
{
    /// <summary>맥에 남아 있는 빌드 파일 하나.</summary>
    internal sealed class MacBuildFile
    {
        /// <summary>맥의 파일 경로.</summary>
        public string Path;
        public MacBuildPlatform Platform;
        public MacBuildStore Store;
        public string Build = "";
        public string Version = "";
        public string Commit = "";
        public DateTime Made;
        public long Bytes;

        /// <summary>올린 시각. 올리지 않았거나 모르면 null.</summary>
        public DateTime? Uploaded;

        public string Name => Path.Substring(Path.LastIndexOf('/') + 1);

        /// <summary>맥 명령이 올릴 수 있는 파일인지. 원스토어와 apk 는 파일만 만든다.</summary>
        public bool Uploadable => Platform == MacBuildPlatform.Ios
            || (Store == MacBuildStore.Google && Path.EndsWith(".aab", StringComparison.Ordinal));

        public string Destination => Platform == MacBuildPlatform.Ios ? "TestFlight" : "구글 플레이 앱 번들";

        /// <summary>이 일이 다룬 파일. 빌드가 파일까지 만들지 못했으면 null.</summary>
        public static MacBuildFile From(MacBuildJob job)
        {
            if (job.Options.File != null)
                return job.Options.File;
            return job.MadePath == null ? null : new MacBuildFile { Path = job.MadePath, Platform = job.Options.Platform, Store = job.Options.Store };
        }
    }

    /// <summary>이 게임의 빌드 파일 목록. 맥의 <c>files.sh list</c> 에서 받는다. 메인 스레드에서만 쓴다.</summary>
    internal static class MacBuildFiles
    {
        private const string Mark = "@@file\t";

        public static IReadOnlyList<MacBuildFile> Files { get; private set; } = Array.Empty<MacBuildFile>();
        public static bool Loading { get; private set; }
        public static bool Loaded { get; private set; }
        public static string Error { get; private set; }

        private static bool _again;

        /// <summary>다음에 목록을 그릴 때 새로 받게 한다.</summary>
        public static void Invalidate()
        {
            Loaded = false;
            Error = null;
            _again = Loading;
        }

        public static async void Load()
        {
            if (Loading)
                return;
            Loading = true;
            Error = null;
            try
            {
                var game = await MacBuildProjectSection.GameNameAsync();
                var folder = await MacBuildScripts.PrepareAsync();
                if (MacBuildScripts.RemoteVersion < MacBuildScripts.BundleOnlyVersion)
                    throw new MacBuildException("맥의 빌드 명령이 아직 옛 버전입니다. 도는 빌드가 끝난 뒤 새로고침하세요.");
                var (code, lines) = await MacBuildShell.RunRemoteScriptAsync($"/bin/zsh {folder}/files.sh list {game}\n", 60_000);
                if (code != 0)
                    throw new MacBuildException(string.Join(" ", lines));
                Files = lines.Where(l => l.StartsWith(Mark, StringComparison.Ordinal)).Select(Parse).Where(f => f != null).ToArray();
                Loaded = true;
            }
            catch (Exception e)
            {
                Error = "파일 목록을 받지 못했습니다. " + e.Message;
            }
            finally
            {
                Loading = false;
                if (_again)
                {
                    _again = false;
                    Loaded = false;
                    Error = null;
                }
                InternalEditorUtility.RepaintAllViews();
            }
        }

        private static MacBuildFile Parse(string line)
        {
            var part = line.Substring(Mark.Length).Split('\t');
            if (part.Length < 8)
                return null;
            return new MacBuildFile
            {
                Platform = part[0] == "ios" ? MacBuildPlatform.Ios : MacBuildPlatform.Android,
                Store = part[0] == "onestore" ? MacBuildStore.OneStore : MacBuildStore.Google,
                Build = part[1],
                Version = part[2],
                Made = Time(part[3]) ?? default,
                Bytes = long.TryParse(part[4], out var bytes) ? bytes : 0,
                Uploaded = Time(part[5]),
                Path = part[6],
                Commit = part[7],
            };
        }

        private static DateTime? Time(string seconds) =>
            long.TryParse(seconds, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
                ? DateTimeOffset.FromUnixTimeSeconds(value).LocalDateTime
                : (DateTime?)null;
    }
}
