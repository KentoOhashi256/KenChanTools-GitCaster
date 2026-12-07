using System;
using System.IO;
using System.Text.RegularExpressions;

namespace KenChanTools.GitCaster
{
    public enum GitHost
    {
        Unknown,
        GitHub,
        Gitea,
    }

    /// <summary>
    /// プロジェクトが入っている Git のリポジトリ。GitHub か Gitea かは、送り先（remote）から見分ける。
    /// ホスト名はその場で使うだけで、ファイルには書かない。
    /// </summary>
    public sealed class RepoInfo
    {
        public string Root;
        public GitHost Host;
        /// <summary>ブラウザで開くリポジトリの場所（例: https://github.com/owner/repo）。</summary>
        public string WebUrl;

        public string HostName => Host == GitHost.GitHub ? "GitHub" : Host == GitHost.Gitea ? "Gitea" : "";

        /// <summary>秘密の値を足す画面。</summary>
        public string SecretsUrl => Host == GitHost.GitHub ? WebUrl + "/settings/secrets/actions/new" : WebUrl + "/settings/actions/secrets";

        /// <summary>自動処理のファイルを置く所のもと（.github か .gitea）。Gitea は .gitea/workflows があると .github/workflows を見ない。</summary>
        public string BaseFolder
        {
            get
            {
                if (Host == GitHost.GitHub) return ".github";
                if (Directory.Exists(Path.Combine(Root, ".gitea", "workflows"))) return ".gitea";
                if (Directory.Exists(Path.Combine(Root, ".github", "workflows"))) return ".github";
                return ".gitea";
            }
        }

        public string WorkflowPath => Path.Combine(Root, BaseFolder, "workflows", "gitcaster.yml");
        public string ScriptFolderRelative => BaseFolder + "/gitcaster";
        public string ScriptFolder => Path.Combine(Root, BaseFolder, "gitcaster");
        public string ScriptPath => Path.Combine(ScriptFolder, "notify.js");
        public string TablePath => Path.Combine(ScriptFolder, "events.csv");

        public static RepoInfo Detect(string startDirectory)
        {
            var dir = new DirectoryInfo(startDirectory);
            while (dir != null)
            {
                var dotGit = Path.Combine(dir.FullName, ".git");
                string gitDir = null;
                if (Directory.Exists(dotGit)) gitDir = dotGit;
                else if (File.Exists(dotGit))
                {
                    var line = File.ReadAllText(dotGit).Trim();
                    if (line.StartsWith("gitdir:", StringComparison.Ordinal))
                    {
                        gitDir = line.Substring(7).Trim();
                        if (!Path.IsPathRooted(gitDir)) gitDir = Path.GetFullPath(Path.Combine(dir.FullName, gitDir));
                        // worktree の場合、設定はもとのリポジトリにある
                        var common = Path.Combine(gitDir, "commondir");
                        if (File.Exists(common)) gitDir = Path.GetFullPath(Path.Combine(gitDir, File.ReadAllText(common).Trim()));
                    }
                }
                if (gitDir != null)
                {
                    var info = new RepoInfo { Root = dir.FullName, Host = GitHost.Unknown };
                    var config = Path.Combine(gitDir, "config");
                    if (File.Exists(config) && TryParseRemote(FindRemoteUrl(File.ReadAllText(config)), out var web, out var host))
                    {
                        info.WebUrl = web;
                        info.Host = host;
                    }
                    return info;
                }
                dir = dir.Parent;
            }
            return null;
        }

        /// <summary>origin の URL。無ければ最初の remote の URL。</summary>
        public static string FindRemoteUrl(string gitConfig)
        {
            string first = null, section = null;
            foreach (var raw in gitConfig.Split('\n'))
            {
                var line = raw.Trim();
                var m = Regex.Match(line, "^\\[remote \"([^\"]+)\"\\]$");
                if (m.Success) { section = m.Groups[1].Value; continue; }
                if (line.StartsWith("[", StringComparison.Ordinal)) { section = null; continue; }
                if (section == null) continue;
                var u = Regex.Match(line, "^url\\s*=\\s*(.+)$");
                if (!u.Success) continue;
                var url = u.Groups[1].Value.Trim();
                if (section == "origin") return url;
                first ??= url;
            }
            return first;
        }

        /// <summary>remote の URL から、ブラウザで開く場所と置き場所の種類を出す。</summary>
        public static bool TryParseRemote(string url, out string webUrl, out GitHost host)
        {
            webUrl = null;
            host = GitHost.Unknown;
            if (string.IsNullOrWhiteSpace(url)) return false;
            url = url.Trim();
            string hostName, path, scheme = "https";
            Match m;
            if ((m = Regex.Match(url, "^(https?)://(?:[^@/]+@)?([^/]+)/(.+)$")).Success)
            {
                scheme = m.Groups[1].Value;
                hostName = m.Groups[2].Value;
                path = m.Groups[3].Value;
            }
            else if ((m = Regex.Match(url, "^ssh://(?:[^@/]+@)?([^/:]+)(?::\\d+)?/(.+)$")).Success)
            {
                hostName = m.Groups[1].Value;
                path = m.Groups[2].Value;
            }
            else if ((m = Regex.Match(url, "^(?:[^@/]+@)?([^/:]+):(.+)$")).Success)
            {
                hostName = m.Groups[1].Value;
                path = m.Groups[2].Value;
            }
            else return false;
            path = Regex.Replace(path.Trim('/'), "\\.git$", "");
            if (path.Split('/').Length < 2) return false;
            webUrl = scheme + "://" + hostName + "/" + path;
            host = hostName.Equals("github.com", StringComparison.OrdinalIgnoreCase) || hostName.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
                ? GitHost.GitHub
                : GitHost.Gitea;
            return true;
        }
    }
}
