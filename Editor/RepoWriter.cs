using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace KenChanTools.GitCaster
{
    /// <summary>使う側のリポジトリへ、自動処理のファイル・送るプログラム・出来事の表を書く。</summary>
    public static class RepoWriter
    {
        static readonly Regex VersionMark = new Regex("gitcaster-version:\\s*(\\S+)");

        public static string PackageRoot
        {
            get
            {
                var info = PackageInfo.FindForAssembly(typeof(RepoWriter).Assembly);
                return info != null ? info.resolvedPath : Path.GetFullPath("Packages/com.kenchantools.gitcaster");
            }
        }

        public static string PackageVersion => PackageInfo.FindForAssembly(typeof(RepoWriter).Assembly)?.version ?? "0.0.0";

        static string Template(string name) => Path.Combine(PackageRoot, "Templates~", name);

        public static EventTable DefaultTable()
        {
            return EventTable.Load(File.ReadAllBytes(Template("events.csv")), out _);
        }

        public static bool IsInstalled(RepoInfo repo) => repo != null && File.Exists(repo.WorkflowPath);

        /// <summary>書いたファイルの版。書いていなければ null。</summary>
        public static string InstalledVersion(RepoInfo repo)
        {
            if (!IsInstalled(repo)) return null;
            using var reader = new StreamReader(repo.WorkflowPath);
            var m = VersionMark.Match(reader.ReadLine() ?? "");
            return m.Success ? m.Groups[1].Value : "";
        }

        public static bool NeedsUpdate(RepoInfo repo)
        {
            var v = InstalledVersion(repo);
            return v != null && v != PackageVersion;
        }

        /// <summary>リポジトリにある出来事の表。無ければ初めの表。</summary>
        public static EventTable LoadTable(RepoInfo repo, out TableIssue issue)
        {
            issue = TableIssue.None;
            if (repo == null || !File.Exists(repo.TablePath)) return DefaultTable();
            return EventTable.Load(File.ReadAllBytes(repo.TablePath), out issue);
        }

        /// <summary>
        /// 3つのファイルを書く。表はそのまま書き、自動処理のファイルは表の「送る」に合わせて作り直す。
        /// 戻り値は、リポジトリの中での書いたファイルの場所。
        /// </summary>
        public static List<string> WriteAll(RepoInfo repo, EventTable table, string runsOn)
        {
            Directory.CreateDirectory(repo.ScriptFolder);
            File.Copy(Template("notify.js"), repo.ScriptPath, true);
            File.WriteAllBytes(repo.TablePath, table.ToBytes());
            WriteWorkflow(repo, table, runsOn);
            return new[] { repo.WorkflowPath, repo.ScriptPath, repo.TablePath }.Select(p => Relative(repo, p)).ToList();
        }

        public static void WriteTable(RepoInfo repo, EventTable table, string runsOn)
        {
            File.WriteAllBytes(repo.TablePath, table.ToBytes());
            WriteWorkflow(repo, table, runsOn);
        }

        /// <summary>パッケージを上げた後: 送るプログラムと自動処理のファイルを新しくし、表には新しい行だけ足す。</summary>
        public static int Update(RepoInfo repo, string runsOn)
        {
            var table = LoadTable(repo, out var issue);
            if (issue != TableIssue.None) throw new InvalidOperationException("出来事の表を読めません");
            int added = table.MergeDefaults(DefaultTable());
            WriteAll(repo, table, runsOn);
            return added;
        }

        /// <summary>表が Excel などで直されていたら、自動処理のファイルを合わせる。合わせたら true。</summary>
        public static bool SyncWorkflowIfTableChanged(RepoInfo repo, string runsOn)
        {
            if (!IsInstalled(repo) || !File.Exists(repo.TablePath)) return false;
            if (File.GetLastWriteTimeUtc(repo.TablePath) <= File.GetLastWriteTimeUtc(repo.WorkflowPath)) return false;
            var table = LoadTable(repo, out var issue);
            if (issue != TableIssue.None) return false;
            WriteWorkflow(repo, table, runsOn);
            return true;
        }

        /// <summary>動かす機械を変えたときなど: 今の表のまま、自動処理のファイルだけを作り直す。</summary>
        public static bool RewriteWorkflow(RepoInfo repo, string runsOn)
        {
            if (!IsInstalled(repo)) return false;
            var table = LoadTable(repo, out var issue);
            if (issue != TableIssue.None) return false;
            WriteWorkflow(repo, table, runsOn);
            return true;
        }

        static void WriteWorkflow(RepoInfo repo, EventTable table, string runsOn)
        {
            var template = File.ReadAllText(Template("workflow.yml"));
            var text = WorkflowBuilder.Build(template, table, repo.Host, repo.ScriptFolderRelative,
                repo.Host == GitHost.GitHub ? "ubuntu-latest" : runsOn, OtherWorkflowNames(repo), PackageVersion);
            Directory.CreateDirectory(Path.GetDirectoryName(repo.WorkflowPath));
            File.WriteAllText(repo.WorkflowPath, text, new UTF8Encoding(false));
        }

        /// <summary>同じリポジトリにある、ほかの自動処理の名前（結果を知らせるため）。</summary>
        public static List<string> OtherWorkflowNames(RepoInfo repo)
        {
            var names = new List<string>();
            var dir = Path.GetDirectoryName(repo.WorkflowPath);
            if (!Directory.Exists(dir)) return names;
            foreach (var file in Directory.GetFiles(dir).Where(f => f.EndsWith(".yml") || f.EndsWith(".yaml")))
            {
                if (Path.GetFullPath(file) == Path.GetFullPath(repo.WorkflowPath)) continue;
                var m = Regex.Match(File.ReadAllText(file), "^name:\\s*(.+?)\\s*$", RegexOptions.Multiline);
                var name = m.Success ? m.Groups[1].Value.Trim().Trim('"', '\'') : Path.GetFileNameWithoutExtension(file);
                if (name.Length > 0) names.Add(name);
            }
            return names;
        }

        public static string Relative(RepoInfo repo, string path) =>
            Path.GetFullPath(path).Substring(Path.GetFullPath(repo.Root).TrimEnd(Path.DirectorySeparatorChar).Length + 1).Replace('\\', '/');
    }

    /// <summary>Unity を開いたとき、Excel で直された表に自動処理のファイルを合わせる。</summary>
    [InitializeOnLoad]
    static class TableWatcher
    {
        static TableWatcher()
        {
            EditorApplication.delayCall += () =>
            {
                try
                {
                    var repo = RepoInfo.Detect(Directory.GetCurrentDirectory());
                    if (repo == null || repo.Host == GitHost.Unknown) return;
                    var settings = LocalStore.LoadProject(Directory.GetCurrentDirectory());
                    if (RepoWriter.SyncWorkflowIfTableChanged(repo, settings.runsOn))
                        UnityEngine.Debug.Log("GitCaster: 出来事の表が直されていたので、自動処理のファイルを合わせました。コミットしてください");
                }
                catch (Exception)
                {
                    // 見るだけの処理なので、失敗しても何もしない
                }
            };
        }
    }
}
