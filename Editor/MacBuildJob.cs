using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace TrueBase.Editor.MacBuild
{
    /// <summary>원격 빌드 한 번에 고른 것.</summary>
    internal sealed class MacBuildOptions
    {
        public MacBuildPlatform Platform;
        public MacBuildStore Store;
        public MacBuildFormat Format;
        public bool Upload;

        /// <summary>깃허브의 브랜치. 비우면 이 PC 에서 작업 중인 브랜치.</summary>
        public string Branch;

        /// <summary>올리지 않은 커밋이 빠진 채로 빌드할지 묻는다(빠지는 커밋 수). 없으면 묻지 않고 멈춘다 — 사람 없이 부르는 코드가 옛 커밋을 스토어에 올리지 않게.</summary>
        public Func<int, bool> ConfirmUnpushed;
    }

    /// <summary>
    /// 원격 빌드 한 번: 깃허브에서 빌드할 커밋을 정함(<see cref="MacBuildSource"/>) → 원격 빌드 명령에 커밋 번호를 넘겨 빌드(·업로드).
    /// 에디터를 막지 않도록 비동기로 돌고, 도는 동안 스크립트 다시 불러오기를 잠근다 —
    /// 풀리면 이 상태가 사라져 띄운 ssh 가 주인 없이 남는다.
    /// </summary>
    internal sealed class MacBuildJob
    {
        private const int MaxLines = 2000;
        private const int ExitBadInput = 2;
        private const int ExitCanceled = 130;

        public static MacBuildJob Current { get; private set; }

        private readonly object _gate = new object();
        private readonly List<string> _lines = new List<string>();
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly string _token = Guid.NewGuid().ToString("N");
        private StreamWriter _log;
        private int _progressId = -1;
        private string _stage = "";
        private string _result;
        private MacBuildSource _source;

        public MacBuildOptions Options { get; }
        public bool Running { get; private set; }
        public bool Succeeded { get; private set; }
        public bool Canceled { get; private set; }
        public string Error { get; private set; }
        public string LogPath { get; private set; }
        public DateTime StartedAt { get; }
        public DateTime FinishedAt { get; private set; }
        public int Version { get; private set; }

        /// <summary>걸린 시간. 도는 중이면 지금까지.</summary>
        public TimeSpan Elapsed => (Running ? DateTime.Now : FinishedAt) - StartedAt;

        public static string ProjectRoot => Directory.GetParent(Application.dataPath)!.FullName;

        private MacBuildJob(MacBuildOptions options)
        {
            Options = options;
            StartedAt = DateTime.Now;
        }

        public string Stage
        {
            get { lock (_gate) return _stage; }
        }

        /// <summary>원격 빌드 명령이 알린 결과 파일 줄(「IPA: …」·「파일: …」).</summary>
        public string Result
        {
            get { lock (_gate) return _result; }
        }

        /// <summary>빌드하는 커밋. 아직 정하지 않았으면 null.</summary>
        public MacBuildSource Source
        {
            get { lock (_gate) return _source; }
        }

        public string[] Lines
        {
            get { lock (_gate) return _lines.ToArray(); }
        }

        public static bool Start(MacBuildOptions options)
        {
            if (Current != null && Current.Running)
                return false;

            Current = new MacBuildJob(options) { Running = true };
            Current.Run();
            return true;
        }

        public void Cancel() => _cancel.Cancel();

        private async void Run()
        {
            var reloadLocked = false;
            try
            {
                OpenLog();
                EditorApplication.LockReloadAssemblies();
                reloadLocked = true;
                _progressId = Progress.Start("Remote Build", null, Progress.Options.Indefinite);
                Progress.RegisterCancelCallback(_progressId, () =>
                {
                    Cancel();
                    return true;
                });
                EditorApplication.update += Pump;

                var token = _cancel.Token;
                if (!MacBuildSettings.IsConfigured)
                    throw new MacBuildException("맥 연결 값을 아직 받지 못했습니다.");

                SetStage("커밋 확인");
                var source = await MacBuildSource.ResolveAsync(ProjectRoot, Options.Branch, Log, token);
                lock (_gate)
                    _source = source;
                if (source.Unpushed > 0)
                {
                    if (Options.ConfirmUnpushed == null)
                        throw new MacBuildException($"깃허브에 올리지 않은 커밋이 {source.Unpushed}개 있습니다. 올린 뒤 빌드하세요.");
                    if (!Options.ConfirmUnpushed(source.Unpushed))
                        throw new OperationCanceledException();
                    token.ThrowIfCancellationRequested();
                }

                SetStage("원격 빌드 명령 확인");
                var (scripts, scriptsMessage) = await MacBuildScripts.EnsureAsync();
                if (scriptsMessage != null)
                    Log((scripts == MacScriptsState.Failed ? "주의: " : "") + scriptsMessage);
                token.ThrowIfCancellationRequested();

                SetStage("맥에 요청");
                await RemoteBuildAsync(source.Commit, source.Repo, token);

                Succeeded = true;
                Log("끝났습니다.");
            }
            catch (OperationCanceledException)
            {
                Canceled = true;
                Error = "취소했습니다.";
                Log(Error);
            }
            catch (MacBuildException e)
            {
                Error = e.Message;
                Log("실패: " + e.Message);
            }
            catch (Exception e)
            {
                Error = e.Message;
                Log("실패: " + e);
            }
            finally
            {
                FinishedAt = DateTime.Now;
                Running = false;
                EditorApplication.update -= Pump;
                if (reloadLocked)
                    EditorApplication.UnlockReloadAssemblies();
                if (_progressId >= 0 && Progress.Exists(_progressId))
                    Progress.Finish(_progressId, Succeeded ? Progress.Status.Succeeded : Canceled ? Progress.Status.Canceled : Progress.Status.Failed);
                CloseLog();
                Bump();

                if (Succeeded)
                    Debug.Log("[Remote Build] 끝났습니다. " + Result + " 로그: " + LogPath);
                else
                    Debug.LogWarning("[Remote Build] " + Error + " 로그: " + LogPath);
            }
        }

        private string PidFile => $"\"$HOME/.truebase-build-{_token}.pid\"";

        private async Task RemoteBuildAsync(string commit, string repo, CancellationToken token)
        {
            var options = Options;
            var args = new StringBuilder();
            args.Append(" --platform ").Append(options.Platform == MacBuildPlatform.Ios ? "ios" : "android");
            args.Append(" --commit ").Append(commit);
            args.Append(" --repo '").Append(repo).Append('\'');
            if (options.Platform == MacBuildPlatform.Android)
            {
                args.Append(" --store ").Append(options.Store == MacBuildStore.Google ? "google" : "onestore");
                args.Append(" --format ").Append(options.Format == MacBuildFormat.Aab ? "aab" : "apk");
            }
            if (options.Upload)
                args.Append(" --upload");

            // tty 없이 돌린다. 맥 도구가 입력을 기다리면 멈추지 않고 실패로 끝나게.
            // 대신 연결을 끊어도 맥 쪽은 계속 돌므로, 프로세스 묶음 번호를 남겨 취소할 때 따로 끈다.
            var command = $"p={PidFile}; echo $$ > \"$p\"; zsh -l {MacBuildShell.RemotePath(MacBuildSettings.RemoteCommand)}{args}; c=$?; rm -f \"$p\"; exit $c";
            Log("맥 명령: " + command);

            // 취소해도 이 연결은 먼저 끊지 않는다. 끊으면 원격 빌드 명령이 「취소됨」을 찍다가 SIGPIPE 로 죽어 정리(잠금 풀기)를 못 한다.
            // 맥에 멈추라고 따로 보내고, 맥 명령이 정리를 끝내 연결이 닫히기를 기다린다.
            var stop = Task.CompletedTask;
            int code;
            token.ThrowIfCancellationRequested();
            using (token.Register(() => stop = StopRemoteAsync()))
                code = await MacBuildShell.RunAsync(MacBuildShell.Ssh, MacBuildShell.SshArguments(command), OnRemoteLine, CancellationToken.None);

            if (token.IsCancellationRequested)
            {
                await stop;
                throw new OperationCanceledException(token);
            }

            if (code == ExitCanceled)
                throw new MacBuildException("원격 빌드가 취소됐습니다.");
            if (code == ExitBadInput)
                throw new MacBuildException("원격 빌드 명령이 시작하지 못했습니다(끝 코드 2). 인자나 맥의 키·서명 파일을 로그에서 확인하세요.");
            if (code == MacBuildShell.SshConnectFailed)
                throw new MacBuildException("맥에 접속하지 못했습니다. 설정의 「맥 연결」에서 「다시 확인」을 눌러 보세요.");
            if (code != 0)
                throw new MacBuildException($"원격 빌드가 실패했습니다(끝 코드 {code}). 로그를 보세요.");
        }

        // 원격 빌드 명령은 단계마다 「== 」로 시작하는 줄을 찍는다. 그 줄을 진행 표시로, 결과 파일 줄은 결과로 쓴다.
        private void OnRemoteLine(string line)
        {
            Log("맥: " + line);
            if (!line.StartsWith("== ", StringComparison.Ordinal))
                return;

            var text = line.Substring(3).Trim();
            lock (_gate)
            {
                if (text.StartsWith("IPA:", StringComparison.Ordinal) || text.StartsWith("파일:", StringComparison.Ordinal))
                    _result = text;
                _stage = text;
            }
            Bump();
        }

        // 원격 빌드 명령은 TERM 을 받으면 유니티·xcodebuild 를 끄고 잠금을 푼다. 그 정리가 끝나도록 기다린 뒤 남은 것만 강제로 끈다.
        private async Task StopRemoteAsync()
        {
            try
            {
                SetStage("원격 빌드 멈추는 중");
                // 접속하자마자 취소하면 번호 파일이 아직 없다. 그냥 지나가면 원격 빌드가 끝까지 돌아 올라가므로 잠깐 기다린다.
                var command = $"f={PidFile}; i=0; while [ ! -s \"$f\" ] && [ $i -lt 15 ]; do sleep 1; i=$((i+1)); done; p=$(cat \"$f\" 2>/dev/null); rm -f \"$f\"; " +
                              "if [ -n \"$p\" ]; then kill -TERM -- -$p 2>/dev/null; " +
                              "i=0; while pgrep -g $p >/dev/null 2>&1 && [ $i -lt 60 ]; do sleep 1; i=$((i+1)); done; " +
                              "kill -KILL -- -$p 2>/dev/null; fi; true";
                await MacBuildShell.RunAsync(MacBuildShell.Ssh, MacBuildShell.SshArguments(command), line => Log("맥: " + line), CancellationToken.None);
                Log("원격 빌드를 멈췄습니다.");
            }
            catch (Exception e)
            {
                Log("원격 빌드를 멈추지 못했습니다. " + e.Message);
            }
        }

        private void SetStage(string stage)
        {
            lock (_gate)
                _stage = stage;
            Log("── " + stage);
        }

        private void Log(string line)
        {
            lock (_gate)
            {
                _lines.Add(line);
                if (_lines.Count > MaxLines)
                    _lines.RemoveRange(0, _lines.Count - MaxLines);
                try
                {
                    _log?.WriteLine($"{DateTime.Now:HH:mm:ss} {line}");
                }
                catch (Exception)
                {
                    // 로그 파일을 못 써도 빌드는 잇는다.
                }
            }
            Bump();
        }

        private void Bump()
        {
            lock (_gate)
                Version++;
        }

        // Progress 는 메인 스레드에서만.
        private void Pump()
        {
            if (_progressId < 0 || !Progress.Exists(_progressId))
                return;
            Progress.SetDescription(_progressId, Stage);
        }

        private void OpenLog()
        {
            var folder = Path.Combine(ProjectRoot, "Logs", "MacBuild");
            Directory.CreateDirectory(folder);
            LogPath = Path.Combine(folder, $"{StartedAt:yyyyMMdd-HHmmss}.log");
            _log = new StreamWriter(LogPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        }

        private void CloseLog()
        {
            lock (_gate)
            {
                _log?.Dispose();
                _log = null;
            }
        }
    }
}
