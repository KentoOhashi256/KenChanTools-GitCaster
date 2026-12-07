using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace KenChanTools.GitCaster
{
    [Serializable]
    public sealed class Member
    {
        /// <summary>GitHub・Gitea のユーザー名（コミットに出る名前ではない）。</summary>
        public string login = "";
        /// <summary>呼び名。文面の {人}さん に出る。</summary>
        public string name = "";
        /// <summary>Discord の番号（ユーザー ID）。</summary>
        public string discordId = "";

        public bool IsComplete => login.Trim().Length > 0 && DiscordId.IsValid(discordId);
        public Member Clone() => (Member)MemberwiseClone();
    }

    public static class DiscordId
    {
        public static bool IsValid(string id) => !string.IsNullOrEmpty(id) && id.Length >= 15 && id.Length <= 25 && id.All(char.IsDigit);

        /// <summary>画面に出すときは、真ん中を隠す。</summary>
        public static string Short(string id) => string.IsNullOrEmpty(id) || id.Length < 9 ? id : id.Substring(0, 4) + "…" + id.Substring(id.Length - 4);
    }

    /// <summary>
    /// 設定した人の PC にだけ置く設定（プロジェクトの外）。送り先の URL もここに置き、リポジトリには書かない。
    /// </summary>
    [Serializable]
    public sealed class ProjectSettings
    {
        public string mineUrl = "";
        public string teamUrl = "";
        public bool mineTested;
        public bool teamTested;
        public bool urlsCopied;
        public bool membersCopied;
        public string runsOn = "";
        public List<Member> members = new List<Member>();
    }

    /// <summary>今までに入れたメンバーの一覧。次のプロジェクトで「前のプロジェクトから選ぶ」に出す。</summary>
    [Serializable]
    sealed class MemberBook
    {
        public List<Member> members = new List<Member>();
    }

    public static class LocalStore
    {
        static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KenChanTools", "GitCaster");

        static string ProjectFile(string projectPath)
        {
            using var sha = SHA1.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(projectPath).ToLowerInvariant()));
            return Path.Combine(Folder, "projects", string.Concat(hash.Take(8).Select(b => b.ToString("x2"))) + ".json");
        }

        public static ProjectSettings LoadProject(string projectPath)
        {
            var path = ProjectFile(projectPath);
            if (!File.Exists(path)) return new ProjectSettings();
            try { return JsonUtility.FromJson<ProjectSettings>(File.ReadAllText(path)) ?? new ProjectSettings(); }
            catch (Exception) { return new ProjectSettings(); }
        }

        public static void SaveProject(string projectPath, ProjectSettings settings)
        {
            var path = ProjectFile(projectPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, JsonUtility.ToJson(settings, true));
            Remember(settings.members);
        }

        public static List<Member> KnownMembers()
        {
            var path = Path.Combine(Folder, "members.json");
            if (!File.Exists(path)) return new List<Member>();
            try { return (JsonUtility.FromJson<MemberBook>(File.ReadAllText(path)) ?? new MemberBook()).members; }
            catch (Exception) { return new List<Member>(); }
        }

        static void Remember(IEnumerable<Member> members)
        {
            var book = KnownMembers();
            foreach (var m in members.Where(m => m.IsComplete))
            {
                var same = book.FindIndex(b => string.Equals(b.login, m.login, StringComparison.OrdinalIgnoreCase));
                if (same >= 0) book[same] = m.Clone();
                else book.Add(m.Clone());
            }
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Path.Combine(Folder, "members.json"), JsonUtility.ToJson(new MemberBook { members = book }, true));
        }
    }

    /// <summary>リポジトリの設定画面に貼る、秘密の値の中身。</summary>
    public static class SecretText
    {
        public const string UrlsName = "GITCASTER_URLS";
        public const string MembersName = "GITCASTER_MEMBERS";

        public static string Urls(string mine, string team) => $"mine={mine.Trim()}\nteam={team.Trim()}";

        public static string Members(IEnumerable<Member> members) =>
            string.Join("\n", members.Where(m => m.IsComplete).Select(m =>
                $"{Clean(m.login)}\t{Clean(string.IsNullOrWhiteSpace(m.name) ? m.login : m.name)}\t{m.discordId.Trim()}"));

        static string Clean(string s) => (s ?? "").Replace("\t", " ").Replace("\r", " ").Replace("\n", " ").Trim();
    }
}
