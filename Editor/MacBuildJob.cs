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

        /// <summary>이미 만든 파일을 올리기만 할 때. 비우면 새로 빌드한다.</summary>
        public MacBuildFile File;

        /// <summary>맥에 있는 파일을 올리기만 하는 일.</summary>
        public static MacBuildOptions ForFile(MacBuildFile file) => new MacBuildOptions
        {
            Platform = file.Platform,
            Store = file.Store,
            Upload = true,
            File = file,
        };

        /// <summary>깃허브의 브랜치. 비우면 이 PC 에서 작업 중인 브랜치.</summary>
        public string Branch;

        /// <summary>올리지 않은 커밋이 빠진 채로 빌드할지 묻는다(빠지는 커밋 수). 없으면 묻지 않고 멈춘다 — 사람 없이 부르는 코드가 옛 커밋을 스토어에 올리지 않게.</summary>
        public Func<int, bool> ConfirmUnpushed;
    }

    /// <summary>창이 그릴 한 순간의 진행.</summary>
    internal readonly struct MacBuildProgressView
    {
        public readonly string Name;
        public readonly int Number;
        public readonly int Count;
        public readonly float Fraction;
        public readonly TimeSpan? Remaining;
        public readonly string Waiting;

        public MacBuildProgressView(string name, int number, int count, float fraction, TimeSpan? remaining, string waiting)
        {
            Name = name;
            Number = number;
            Count = count;
            Fraction = fraction;
            Remaining = remaining;
            Waiting = waiting;
        }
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
        private const string RequestStage = "맥에 요청";

        public static MacBuildJob Current { get; private set; }

        private readonly object _gate = new object();
        private readonly List<string> _lines = new List<string>();
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly string _token = Guid.NewGuid().ToString("N");
        private StreamWriter _log;
        private int _progressId = -1;
        private string _stage = "";
        private string _result;
        private string _madePath;
        private MacBuildProgress _progress;
        private List<string> _reasons;
        private bool _marked;
        private bool _readingFailure;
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

        /// <summary>이 빌드가 맥에 만든 파일. 아직 만들지 못했으면 null.</summary>
        public string MadePath
        {
            get { lock (_gate) return _madePath; }
        }

        /// <summary>전체 진행. 맥 명령이 단계를 알리기 전, 알리지 않는 명령(직접 만든 것), 취소한 뒤에는 null.</summary>
        public MacBuildProgressView? Progress
        {
            get
            {
                lock (_gate)
                {
                    // 멈추는 동안은 단계 대신 멈추는 중이라는 글이 보여야 한다.
                    if (_progress == null || !_marked || _cancel.IsCancellationRequested)
                        return null;
                    var now = DateTime.UtcNow;
                    return new MacBuildProgressView(_progress.Name, _progress.Number, _progress.Count, _progress.Fraction(now), _progress.Remaining(now), _progress.Waiting);
                }
            }
        }

        // 맥이 알린 실패 까닭. 맥까지 가지 않았거나 까닭을 알리지 않았으면 null.
        private string RemoteReason
        {
            get { lock (_gate) return _reasons == null || _reasons.Count == 0 ? null : string.Join("\n", _reasons); }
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
                _progressId = UnityEditor.Progress.Start("원격 빌드");
                UnityEditor.Progress.RegisterCancelCallback(_progressId, () =>
                {
                    Cancel();
                    return true;
                });
                EditorApplication.update += Pump;

                var token = _cancel.Token;
                if (!MacBuildSettings.IsConfigured)
                    throw new MacBuildException("맥 연결 값을 아직 받지 못했습니다.");

                if (Options.File == null)
                    await ResolveSourceAsync(token);

                SetStage("원격 빌드 명령 확인");
                var (scripts, scriptsMessage) = await MacBuildScripts.EnsureAsync();
                if (scriptsMessage != null)
                    Log((scripts == MacScriptsState.Failed ? "주의: " : "") + scriptsMessage);
                token.ThrowIfCancellationRequested();
                // 창에는 앱 번들만 올린다고 보이는데 옛 명령이 출시까지 해 버리지 않게 멈춘다.
                if (Options.Upload && (Options.Platform == MacBuildPlatform.Android || Options.File != null)
                    && scripts != MacScriptsState.NotManaged && MacBuildScripts.RemoteVersion < MacBuildScripts.BundleOnlyVersion)
                    throw new MacBuildException(scripts == MacScriptsState.Busy
                        ? "다른 빌드가 도는 중이라 원격 빌드 명령을 새 버전으로 바꾸지 못했습니다. 그 빌드가 끝난 뒤 다시 시작하세요."
                        : scriptsMessage);

                SetStage(RequestStage);
                // 확인창에서 기다린 시간이 준비 시간으로 남지 않게 여기서부터 잰다.
                lock (_gate)
                    _progress = new MacBuildProgress(Options, DateTime.UtcNow);
                await RunRemoteAsync(Options.File == null ? BuildCommand() : UploadCommand(), token);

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
                lock (_gate)
                {
                    if (!Canceled)
                        _progress?.Save(Succeeded, DateTime.UtcNow);
                }
                EditorApplication.update -= Pump;
                if (reloadLocked)
                    EditorApplication.UnlockReloadAssemblies();
                if (_progressId >= 0 && UnityEditor.Progress.Exists(_progressId))
                    UnityEditor.Progress.Finish(_progressId, Succeeded ? UnityEditor.Progress.Status.Succeeded
                        : Canceled ? UnityEditor.Progress.Status.Canceled : UnityEditor.Progress.Status.Failed);
                CloseLog();
                Bump();

                if (Succeeded)
                    Debug.Log("[원격 빌드] 끝났습니다. " + Result + " 로그: " + LogPath);
                else
                    Debug.LogWarning("[원격 빌드] " + Error + "\n로그: " + LogPath);
            }
        }

        private string PidFile => $"\"$HOME/.truebase-build-{_token}.pid\"";

        private async Task ResolveSourceAsync(CancellationToken token)
        {
            SetStage("커밋 확인");
            var source = await MacBuildSource.ResolveAsync(ProjectRoot, Options.Branch, Log, token);
            lock (_gate)
                _source = source;
            if (source.Unpushed == 0)
                return;
            if (Options.ConfirmUnpushed == null)
                throw new MacBuildException($"깃허브에 올리지 않은 커밋이 {source.Unpushed}개 있습니다. 올린 뒤 빌드하세요.");
            if (!Options.ConfirmUnpushed(source.Unpushed))
                throw new OperationCanceledException();
            token.ThrowIfCancellationRequested();
        }

        private string UploadCommand()
        {
            var folder = MacBuildScripts.RemoteFolder
                         ?? throw new MacBuildException("운영 콘솔에 적힌 원격 빌드 명령이 패키지 명령(build.sh)이 아니라 파일을 올릴 수 없습니다.");
            return MacBuildShell.RemotePath(folder + "/files.sh") + " upload " + MacBuildShell.RemotePath(Options.File.Path);
        }

        private string BuildCommand()
        {
            var options = Options;
            var source = Source;
            var args = new StringBuilder();
            args.Append(" --platform ").Append(options.Platform == MacBuildPlatform.Ios ? "ios" : "android");
            args.Append(" --commit ").Append(source.Commit);
            args.Append(" --repo '").Append(source.Repo).Append('\'');
            if (options.Platform == MacBuildPlatform.Android)
            {
                args.Append(" --store ").Append(options.Store == MacBuildStore.Google ? "google" : "onestore");
                args.Append(" --format ").Append(options.Format == MacBuildFormat.Aab ? "aab" : "apk");
            }
            if (options.Upload)
                args.Append(" --upload");
            return MacBuildShell.RemotePath(MacBuildSettings.RemoteCommand) + args;
        }

        private async Task RunRemoteAsync(string remote, CancellationToken token)
        {
            // tty 없이 돌린다. 맥 도구가 입력을 기다리면 멈추지 않고 실패로 끝나게.
            // 대신 연결을 끊어도 맥 쪽은 계속 돌므로, 프로세스 묶음 번호를 남겨 취소할 때 따로 끈다.
            var command = $"p={PidFile}; echo $$ > \"$p\"; TB_MARKS=1 zsh -l {remote}; c=$?; rm -f \"$p\"; exit $c";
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

            if (code == 0)
                return;
            if (code == ExitCanceled)
                throw new MacBuildException("원격 빌드가 취소됐습니다.");
            if (RemoteReason is { } reason)
                throw new MacBuildException(reason);
            if (code == MacBuildShell.SshConnectFailed)
                throw new MacBuildException(Result != null || Stage != RequestStage
                    ? "도중에 맥과 연결이 끊겼습니다. 맥이 켜져 있고 인터넷에 연결돼 있는지 확인하세요."
                    : "맥에 접속하지 못했습니다. 설정의 「맥 연결」에서 「다시 확인」을 눌러 보세요.");
            throw new MacBuildException(code == ExitBadInput
                ? "원격 빌드 명령이 시작하지 못했습니다(끝 코드 2). 인자나 맥의 키·서명 파일을 로그에서 확인하세요."
                : $"원인을 알 수 없이 멈췄습니다(끝 코드 {code}). 아래 로그의 마지막 줄을 확인하세요.");
        }

        // 원격 빌드 명령은 단계마다 「== 」로 시작하는 줄을 찍는다. 그 줄을 진행 표시로, 결과 파일 줄은 결과로 쓴다.
        private void OnRemoteLine(string line)
        {
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                OnMark(line);
                return;
            }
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

        // 맥 명령의 report.sh 가 찍는 줄. 로그에는 같은 내용이 사람이 읽을 줄로 따로 온다.
        private void OnMark(string line)
        {
            lock (_gate)
            {
                _marked = true;
                var at = line.IndexOf(' ');
                var name = at < 0 ? line : line.Substring(0, at);
                var value = at < 0 ? "" : line.Substring(at + 1);
                switch (name)
                {
                    case "@@step":
                        _progress?.Enter(value, DateTime.UtcNow);
                        break;
                    case "@@made":
                        _madePath = value;
                        break;
                    case "@@fail":
                        // 문제에 가장 가까운 명령이 먼저 알린다. 뒤따르는 것은 그것을 부른 명령의 두루뭉술한 말이다.
                        _readingFailure = _reasons == null;
                        if (_readingFailure)
                            _reasons = new List<string>();
                        break;
                    case "@@why":
                        if (_readingFailure)
                            _reasons.Add(value);
                        break;
                }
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

        // 유니티 진행 표시는 메인 스레드에서만.
        private void Pump()
        {
            if (_progressId < 0 || !UnityEditor.Progress.Exists(_progressId))
                return;
            var progress = Progress;
            if (progress is { } p)
                UnityEditor.Progress.Report(_progressId, p.Fraction, p.Waiting ?? p.Name);
            else
                UnityEditor.Progress.SetDescription(_progressId, Stage);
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
