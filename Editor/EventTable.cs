using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace KenChanTools.GitCaster
{
    /// <summary>出来事の表の1行。1行が1つの通知。</summary>
    public sealed class EventRow
    {
        public const string MineChannel = "自分の番";
        public const string TeamChannel = "チームの動き";
        const string GitHubOnly = "（GitHub だけ）";
        const string GiteaOnly = "（Gitea だけ）";

        public string Id;
        public bool Send;
        public string Channel;
        public string Name;
        public string Text;

        public bool IsMine => Channel == MineChannel;

        /// <summary>出来事の名前から「（GitHub だけ）」などを除いた物。</summary>
        public string DisplayName => Name.Replace(GitHubOnly, "").Replace(GiteaOnly, "").Trim();

        public bool IsAvailableOn(GitHost host)
        {
            if (host == GitHost.GitHub) return !Name.Contains(GiteaOnly);
            if (host == GitHost.Gitea) return !Name.Contains(GitHubOnly);
            return true;
        }

        public EventRow Clone() => (EventRow)MemberwiseClone();
    }

    public enum TableIssue
    {
        None,
        /// <summary>UTF-8 として読めない（Excel の古い形式の CSV など）。</summary>
        WrongEncoding,
        /// <summary>見出しが足りない。</summary>
        MissingHeader,
    }

    /// <summary>出来事の表（CSV）。列は「番号・送る・チャンネル・出来事・文面」。Excel で開けるよう BOM 付き UTF-8・CRLF で書く。</summary>
    public sealed class EventTable
    {
        public static readonly string[] Header = { "番号", "送る", "チャンネル", "出来事", "文面" };
        const string SendText = "送る";
        const string DontSendText = "送らない";

        public readonly List<EventRow> Rows = new List<EventRow>();

        public EventRow Find(string id) => Rows.FirstOrDefault(r => r.Id == id);

        public static EventTable Load(byte[] bytes, out TableIssue issue)
        {
            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                issue = TableIssue.WrongEncoding;
                return null;
            }
            return Parse(text, out issue);
        }

        public static EventTable Parse(string text, out TableIssue issue)
        {
            issue = TableIssue.None;
            if (text.Length > 0 && text[0] == '﻿') text = text.Substring(1);
            if (text.IndexOf('�') >= 0) { issue = TableIssue.WrongEncoding; return null; }
            var rows = Csv.Parse(text);
            if (rows.Count == 0) { issue = TableIssue.MissingHeader; return null; }
            var header = rows[0].Select(h => h.Trim()).ToList();
            int idCol = header.IndexOf("番号"), sendCol = header.IndexOf("送る"), chCol = header.IndexOf("チャンネル"),
                nameCol = header.IndexOf("出来事"), textCol = header.IndexOf("文面");
            if (idCol < 0 || sendCol < 0 || chCol < 0 || nameCol < 0 || textCol < 0) { issue = TableIssue.MissingHeader; return null; }
            var table = new EventTable();
            foreach (var r in rows.Skip(1))
            {
                string Get(int i) => i < r.Count ? r[i] : "";
                var id = Get(idCol).Trim();
                if (id.Length == 0 || table.Find(id) != null) continue;
                table.Rows.Add(new EventRow
                {
                    Id = id,
                    Send = Get(sendCol).Trim() == SendText,
                    Channel = Get(chCol).Trim() == EventRow.MineChannel ? EventRow.MineChannel : EventRow.TeamChannel,
                    Name = Get(nameCol).Trim(),
                    Text = Get(textCol),
                });
            }
            return table;
        }

        public string ToCsv()
        {
            var sb = new StringBuilder();
            sb.Append('﻿');
            sb.Append(string.Join(",", Header.Select(Csv.Quote))).Append("\r\n");
            foreach (var r in Rows)
            {
                sb.Append(string.Join(",", new[] { r.Id, r.Send ? SendText : DontSendText, r.Channel, r.Name, r.Text }.Select(Csv.Quote))).Append("\r\n");
            }
            return sb.ToString();
        }

        public byte[] ToBytes() => new UTF8Encoding(false).GetBytes(ToCsv());

        /// <summary>
        /// パッケージの初めの表にあって、この表に無い行を足す。入れた人が直した行は変えない。
        /// 足した行は、初めの表で直前にある行の後ろへ置く。戻り値は足した行の数。
        /// </summary>
        public int MergeDefaults(EventTable defaults)
        {
            int added = 0;
            string previous = null;
            foreach (var d in defaults.Rows)
            {
                if (Find(d.Id) == null)
                {
                    int at = previous == null ? 0 : Rows.FindIndex(r => r.Id == previous) + 1;
                    if (at <= 0 && previous != null) at = Rows.Count;
                    Rows.Insert(at, d.Clone());
                    added++;
                }
                previous = d.Id;
            }
            return added;
        }

        public EventTable Clone()
        {
            var t = new EventTable();
            t.Rows.AddRange(Rows.Select(r => r.Clone()));
            return t;
        }
    }

    static class Csv
    {
        public static List<List<string>> Parse(string text)
        {
            var rows = new List<List<string>>();
            var row = new List<string>();
            var field = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quoted)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                        else quoted = false;
                    }
                    else field.Append(c);
                }
                else if (c == '"') quoted = true;
                else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    row.Add(field.ToString()); field.Clear();
                    if (row.Any(f => f.Length > 0)) rows.Add(row);
                    row = new List<string>();
                }
                else field.Append(c);
            }
            row.Add(field.ToString());
            if (row.Any(f => f.Length > 0)) rows.Add(row);
            return rows;
        }

        public static string Quote(string s)
        {
            s ??= "";
            return s.IndexOfAny(new[] { '"', ',', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
    }
}
