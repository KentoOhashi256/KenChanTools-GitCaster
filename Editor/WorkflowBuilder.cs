using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace KenChanTools.GitCaster
{
    /// <summary>
    /// 出来事の表で「送る」にした行だけで動く、自動処理のファイルを作る。
    /// 送らない出来事で自動処理が動くと、無料枠や機械の時間を使うため。
    /// </summary>
    public static class WorkflowBuilder
    {
        // 種類（action）の無い出来事
        static readonly HashSet<string> NoTypes = new HashSet<string>
        {
            "push", "create", "delete", "status", "gollum", "fork", "page_build", "public", "repository_dispatch",
        };

        // 自分の番の行が、どの出来事で起きるか
        static readonly Dictionary<string, string[]> MineTriggers = new Dictionary<string, string[]>
        {
            ["mine.review_requested"] = new[] { "pull_request.review_requested" },
            ["mine.ready_for_review"] = new[] { "pull_request.ready_for_review" },
            ["mine.fixed_after_changes"] = new[] { "pull_request.synchronize" },
            ["mine.approved"] = new[] { "pull_request_review.submitted", "pull_request_review_comment.*gitea" },
            ["mine.changes_requested"] = new[] { "pull_request_review.submitted", "pull_request_review_comment.*gitea" },
            ["mine.reviewed"] = new[] { "pull_request_review.submitted", "pull_request_review_comment.*gitea" },
            ["mine.merged"] = new[] { "pull_request.closed" },
            ["mine.closed"] = new[] { "pull_request.closed" },
            ["mine.pr_assigned"] = new[] { "pull_request.assigned" },
            ["mine.issue_assigned"] = new[] { "issues.assigned" },
            ["mine.comment"] = new[] { "issue_comment.created", "pull_request_review_comment.created" },
            ["mine.mentioned"] = new[] { "issues.opened", "pull_request.opened", "issue_comment.created", "pull_request_review.submitted", "pull_request_review_comment.created" },
            ["mine.issue_completed"] = new[] { "issues.closed" },
            ["mine.issue_reopened"] = new[] { "issues.reopened" },
            ["mine.run_failed"] = new[] { "workflow_run.completed" },
            ["mine.run_succeeded"] = new[] { "workflow_run.completed" },
        };

        /// <summary>出来事の名前 → 種類の一覧（null は種類を絞らない）。</summary>
        public static SortedDictionary<string, SortedSet<string>> Triggers(EventTable table, GitHost host)
        {
            var result = new SortedDictionary<string, SortedSet<string>>();
            void Add(string key)
            {
                var gitea = key.EndsWith("gitea");
                if (gitea)
                {
                    if (host != GitHost.Gitea) return;
                    key = key.Substring(0, key.Length - "gitea".Length);
                }
                var dot = key.IndexOf('.');
                var ev = dot < 0 ? key : key.Substring(0, dot);
                var type = dot < 0 ? null : key.Substring(dot + 1);
                if (ev == "pull_request") ev = "pull_request_target"; // 向き先のブランチの側で受け取る
                if (NoTypes.Contains(ev) || type == "*") type = null;
                if (!result.TryGetValue(ev, out var set))
                {
                    set = type == null ? null : new SortedSet<string>();
                    result[ev] = set;
                }
                if (set == null) return;
                if (type == null) result[ev] = null;
                else set.Add(type);
            }

            foreach (var row in table.Rows.Where(r => r.Send && r.IsAvailableOn(host)))
            {
                if (MineTriggers.TryGetValue(row.Id, out var keys))
                {
                    foreach (var k in keys) Add(k);
                    continue;
                }
                var colon = row.Id.IndexOf(':');
                Add(colon < 0 ? row.Id : row.Id.Substring(0, colon));
            }
            return result;
        }

        /// <summary>自動処理のファイルの「on:」の中身。</summary>
        public static string OnBlock(EventTable table, GitHost host, IEnumerable<string> otherWorkflows)
        {
            var triggers = Triggers(table, host);
            var others = (otherWorkflows ?? Enumerable.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList();
            // 自動処理の結果は、ほかの自動処理の名前を並べないと受け取れない
            if (others.Count == 0) triggers.Remove("workflow_run");
            if (triggers.Count == 0) return "  workflow_dispatch:";

            var sb = new StringBuilder();
            foreach (var kv in triggers)
            {
                sb.Append("  ").Append(kv.Key).Append(":\n");
                if (kv.Key == "workflow_run")
                {
                    sb.Append("    workflows: [").Append(string.Join(", ", others.Select(YamlString))).Append("]\n");
                }
                if (kv.Value != null && kv.Value.Count > 0)
                {
                    sb.Append("    types: [").Append(string.Join(", ", kv.Value)).Append("]\n");
                }
            }
            return sb.ToString().TrimEnd('\n');
        }

        public static string Build(string template, EventTable table, GitHost host, string scriptFolder, string runsOn, IEnumerable<string> otherWorkflows, string version)
        {
            return template
                .Replace("{{ON}}", OnBlock(table, host, otherWorkflows))
                .Replace("{{RUNS_ON}}", string.IsNullOrWhiteSpace(runsOn) ? "ubuntu-latest" : runsOn.Trim())
                .Replace("{{DIR}}", scriptFolder)
                .Replace("{{VERSION}}", version)
                .Replace("\r\n", "\n");
        }

        static string YamlString(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
