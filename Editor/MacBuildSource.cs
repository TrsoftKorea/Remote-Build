using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TrueBase.Editor.MacBuild
{
    /// <summary>
    /// 맥에 맡길 커밋을 정한다. 브랜치를 고르면 깃허브(origin)에 올라간 그 브랜치의 최신 커밋, 고르지 않으면 이 PC 의 현재 커밋.
    /// 이 PC 의 작업 폴더와 브랜치는 바꾸지 않는다.
    /// </summary>
    internal sealed class MacBuildSource
    {
        public string Commit { get; private set; }
        public string Repo { get; private set; }

        /// <summary>창에 보일 한 줄 — 브랜치, 커밋 번호, 제목.</summary>
        public string Label { get; private set; }

        /// <summary>빌드에 안 들어가는 이 PC 의 변경. 없으면 null.</summary>
        public string Excluded { get; private set; }

        private MacBuildSource()
        {
        }

        /// <param name="branch">깃허브의 브랜치. 비우면 현재 커밋.</param>
        public static async Task<MacBuildSource> ResolveAsync(string root, string branch, Action<string> log, CancellationToken token)
        {
            var (code, changed) = await GitAsync(root, token, "status", "--porcelain", "--untracked-files=no");
            if (code != 0)
                throw new MacBuildException("이 프로젝트에서 깃을 읽지 못했습니다. " + string.Join(" ", changed.Take(3)));

            var current = await CurrentBranchAsync(root, token);
            string commit;
            var unpushed = 0;
            if (string.IsNullOrEmpty(branch))
            {
                List<string> lines;
                (code, lines) = await GitAsync(root, token, "fetch", "--quiet", "origin");
                if (code != 0)
                    throw new MacBuildException("깃허브에서 최신 상태를 받지 못했습니다. " + string.Join(" ", lines.Take(3)));
                commit = await CommitAsync(root, "HEAD", token);
                (code, lines) = await GitAsync(root, token, "branch", "-r", "--contains", "HEAD");
                if (code != 0 || lines.All(string.IsNullOrWhiteSpace))
                    throw new MacBuildException("깃허브에 올리지 않은 커밋이 있습니다. 올린 뒤 누르세요.");
            }
            else
            {
                // 이 PC 에 남은 옛 기록이 아니라 깃허브의 지금 것으로 빌드한다. 지워진 브랜치면 여기서 멈춘다.
                if (!(await RemoteBranchesAsync(root, token)).Contains(branch))
                    throw new MacBuildException($"깃허브에 「{branch}」 브랜치가 없습니다. 브랜치를 다시 고르세요.");
                List<string> lines;
                (code, lines) = await GitAsync(root, token, "fetch", "--quiet", "origin", $"+refs/heads/{branch}:refs/remotes/origin/{branch}");
                if (code != 0)
                    throw new MacBuildException("깃허브에서 최신 상태를 받지 못했습니다. " + string.Join(" ", lines.Take(3)));
                commit = await CommitAsync(root, $"refs/remotes/origin/{branch}", token);
                if (branch == current)
                {
                    (code, lines) = await GitAsync(root, token, "rev-list", "--count", commit + "..HEAD");
                    if (code == 0)
                        int.TryParse(lines.FirstOrDefault(), out unpushed);
                }
                else
                {
                    // 다른 브랜치를 빌드하면 여기서 고치던 것은 상관이 없다.
                    changed.Clear();
                }
            }

            var (_, title) = await GitAsync(root, token, "log", "-1", "--format=%h %s", commit);
            var name = string.IsNullOrEmpty(branch) ? current : branch;
            var source = new MacBuildSource
            {
                Commit = commit,
                Label = (string.IsNullOrEmpty(name) ? "" : name + ": ") + (title.FirstOrDefault() ?? commit),
                Repo = await RepoAsync(root, token),
                Excluded = ExcludedText(changed.Count, unpushed),
            };
            log("커밋: " + source.Label);
            log("저장소: " + source.Repo);
            // 여러 세션이 한 폴더를 같이 쓰면 커밋 안 한 변경이 늘 있다. 막지 않고 빠진다는 것만 알린다.
            if (source.Excluded != null)
                log(source.Excluded);
            foreach (var line in changed.Take(10))
                log("  " + line.Trim());
            if (changed.Count > 10)
                log($"  외 {changed.Count - 10}개");
            return source;
        }

        /// <summary>깃허브에 있는 브랜치 이름. 이름순.</summary>
        public static async Task<List<string>> RemoteBranchesAsync(string root, CancellationToken token)
        {
            var (code, lines) = await GitAsync(root, token, "ls-remote", "--heads", "origin");
            if (code != 0)
                throw new MacBuildException("깃허브에서 브랜치 목록을 받지 못했습니다. " + string.Join(" ", lines.Take(3)));
            return lines.Select(l => Regex.Match(l, "^[0-9a-f]{40,64}\trefs/heads/(.+)$"))
                .Where(m => m.Success)
                .Select(m => m.Groups[1].Value)
                .OrderBy(b => b, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>이 PC 에서 작업 중인 브랜치. 브랜치 없이 커밋만 꺼내 둔 상태면 빈 글.</summary>
        public static async Task<string> CurrentBranchAsync(string root, CancellationToken token)
        {
            var (code, lines) = await GitAsync(root, token, "symbolic-ref", "--quiet", "--short", "HEAD");
            return code == 0 ? lines.FirstOrDefault()?.Trim() ?? "" : "";
        }

        private static string ExcludedText(int uncommitted, int unpushed)
        {
            var parts = new List<string>();
            if (unpushed > 0)
                parts.Add($"올리지 않은 커밋 {unpushed}개");
            if (uncommitted > 0)
                parts.Add($"커밋하지 않은 변경 {uncommitted}개");
            return parts.Count == 0 ? null : string.Join("와 ", parts) + "는 이 빌드에 들어가지 않습니다.";
        }

        private static async Task<string> CommitAsync(string root, string name, CancellationToken token)
        {
            var (code, lines) = await GitAsync(root, token, "rev-parse", "--verify", name + "^{commit}");
            var commit = lines.FirstOrDefault()?.Trim() ?? "";
            if (code != 0 || !Regex.IsMatch(commit, "^[0-9a-f]{40,64}$"))
                throw new MacBuildException("빌드할 커밋을 읽지 못했습니다.");
            return commit;
        }

        private static async Task<string> RepoAsync(string root, CancellationToken token)
        {
            var (code, lines) = await GitAsync(root, token, "remote", "get-url", "origin");
            var repo = RepoForMac(lines.FirstOrDefault());
            if (code != 0 || repo == null)
                throw new MacBuildException("이 프로젝트의 깃허브 주소(origin)를 읽지 못했습니다.");
            return repo;
        }

        // 맥은 자기 깃허브 로그인으로 받는다. 주소에 박힌 계정·토큰은 맥 명령과 로그에 남지 않게 뗀다.
        // 맥 셸에 작은따옴표로 넘기므로 주소에 쓰는 글자만 받는다.
        private static string RepoForMac(string url)
        {
            url = url?.Trim();
            if (string.IsNullOrEmpty(url))
                return null;
            var scheme = url.IndexOf("://", StringComparison.Ordinal);
            if (scheme > 0)
            {
                var at = url.IndexOf('@', scheme + 3);
                var slash = url.IndexOf('/', scheme + 3);
                if (at > 0 && (slash < 0 || at < slash))
                    url = url.Substring(0, scheme + 3) + url.Substring(at + 1);
            }
            return Regex.IsMatch(url, @"^[A-Za-z0-9@:/._~+-]+$") ? url : null;
        }

        private static async Task<(int Code, List<string> Lines)> GitAsync(string root, CancellationToken token, params string[] args)
        {
            var lines = new List<string>();
            var errors = new List<string>();
            var code = await MacBuildShell.RunAsync(MacBuildShell.Git, MacBuildShell.Join(args),
                line => { lock (lines) lines.Add(line); }, token, root,
                line => { lock (errors) errors.Add(line); });
            // 성공해도 깃은 경고를 오류 출력에 찍는다. 섞으면 그 줄을 브랜치나 커밋으로 읽는다.
            return (code, code == 0 ? lines : errors.Concat(lines).ToList());
        }
    }
}
