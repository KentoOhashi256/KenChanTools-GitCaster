using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;

namespace KenChanTools.GitCaster.Tests
{
    // 名前・番号・URL は全部作り物
    public class EventTableTests
    {
        const string Small = "﻿番号,送る,チャンネル,出来事,文面\r\na,送る,自分の番,x,\"こんにちは, \"\"世界\"\"\"\r\nb,送らない,チームの動き,y（GitHub だけ）,z\r\n";

        [Test]
        public void 見出し_BOM_引用符を読める()
        {
            var t = EventTable.Parse(Small, out var issue);
            Assert.AreEqual(TableIssue.None, issue);
            Assert.AreEqual("こんにちは, \"世界\"", t.Find("a").Text);
            Assert.IsTrue(t.Find("a").IsMine);
            Assert.IsFalse(t.Find("b").Send);
        }

        [Test]
        public void 書いて読み直すと同じになる()
        {
            var t = EventTable.Parse(Small, out _);
            Assert.AreEqual(Small, t.ToCsv());
        }

        [Test]
        public void 古い形式のCSVは知らせる()
        {
            var shiftJisLike = new byte[] { 0x94, 0xD4, 0x8D, 0x86, 0x2C, 0x0A };
            Assert.IsNull(EventTable.Load(shiftJisLike, out var issue));
            Assert.AreEqual(TableIssue.WrongEncoding, issue);
        }

        [Test]
        public void 新しい行だけ足し_直した文面は変えない()
        {
            var user = EventTable.Parse("番号,送る,チャンネル,出来事,文面\na,送らない,自分の番,x,直した文面\nc,送る,チームの動き,z,c\n", out _);
            var defaults = EventTable.Parse("番号,送る,チャンネル,出来事,文面\na,送る,自分の番,x,初めの文面\nb,送る,チームの動き,y,b\nc,送る,チームの動き,z,c\n", out _);
            Assert.AreEqual(1, user.MergeDefaults(defaults));
            CollectionAssert.AreEqual(new[] { "a", "b", "c" }, user.Rows.Select(r => r.Id).ToArray());
            Assert.AreEqual("直した文面", user.Find("a").Text);
            Assert.IsFalse(user.Find("a").Send);
        }

        [Test]
        public void 届かない置き場所の行を見分ける()
        {
            var t = EventTable.Parse(Small, out _);
            Assert.IsTrue(t.Find("b").IsAvailableOn(GitHost.GitHub));
            Assert.IsFalse(t.Find("b").IsAvailableOn(GitHost.Gitea));
            Assert.AreEqual("y", t.Find("b").DisplayName);
        }

        [Test]
        public void パッケージの初めの表を読める()
        {
            var path = Path.GetFullPath("Packages/com.kenchantools.gitcaster/Templates~/events.csv");
            var t = EventTable.Load(File.ReadAllBytes(path), out var issue);
            Assert.AreEqual(TableIssue.None, issue);
            Assert.AreEqual(162, t.Rows.Count);
            Assert.AreEqual(16, t.Rows.Count(r => r.IsMine));
        }
    }

    public class WorkflowBuilderTests
    {
        static EventTable Table(params string[] sendIds)
        {
            var path = Path.GetFullPath("Packages/com.kenchantools.gitcaster/Templates~/events.csv");
            var t = EventTable.Load(File.ReadAllBytes(path), out _);
            foreach (var r in t.Rows) r.Send = sendIds.Contains(r.Id);
            return t;
        }

        [Test]
        public void 送る行だけで動き_PRは向き先の側で受け取る()
        {
            var on = WorkflowBuilder.OnBlock(Table("push:one", "pull_request.opened:normal", "pull_request.closed:merged"), GitHost.GitHub, null) + "\n";
            StringAssert.Contains("  push:\n", on);
            StringAssert.Contains("  pull_request_target:\n    types: [closed, opened]", on);
            StringAssert.DoesNotContain("issues", on);
            StringAssert.DoesNotContain("pull_request:", on);
        }

        [Test]
        public void 自分の番の行も出来事に直す()
        {
            var on = WorkflowBuilder.OnBlock(Table("mine.comment"), GitHost.GitHub, null) + "\n";
            StringAssert.Contains("  issue_comment:\n    types: [created]", on);
            StringAssert.Contains("  pull_request_review_comment:\n    types: [created]", on);
        }

        [Test]
        public void Giteaではコメントだけのレビューも受け取る()
        {
            var gitea = WorkflowBuilder.OnBlock(Table("mine.reviewed"), GitHost.Gitea, null) + "\n";
            StringAssert.Contains("  pull_request_review_comment:\n", gitea);
            StringAssert.DoesNotContain("pull_request_review_comment:\n    types", gitea);
            var github = WorkflowBuilder.OnBlock(Table("mine.reviewed"), GitHost.GitHub, null);
            StringAssert.DoesNotContain("pull_request_review_comment", github);
        }

        [Test]
        public void 自動処理の結果は_ほかの自動処理の名前を並べる()
        {
            var none = WorkflowBuilder.OnBlock(Table("mine.run_failed"), GitHost.GitHub, new string[0]);
            Assert.AreEqual("  workflow_dispatch:", none);
            var some = WorkflowBuilder.OnBlock(Table("mine.run_failed"), GitHost.GitHub, new[] { "ビルド", "テスト \"夜\"" });
            StringAssert.Contains("  workflow_run:\n    workflows: [\"ビルド\", \"テスト \\\"夜\\\"\"]\n    types: [completed]", some);
        }

        [Test]
        public void ひな形の置き換えを全部埋める()
        {
            var template = File.ReadAllText(Path.GetFullPath("Packages/com.kenchantools.gitcaster/Templates~/workflow.yml"));
            var text = WorkflowBuilder.Build(template, Table("push:one"), GitHost.Gitea, ".gitea/gitcaster", "notify", null, "0.1.0");
            Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(text, @"\{\{[A-Z_]+\}\}"), text);
            StringAssert.Contains("runs-on: notify", text);
            StringAssert.Contains("node .gitea/gitcaster/notify.js .gitea/gitcaster/events.csv", text);
            StringAssert.Contains("gitcaster-version: 0.1.0", text.Split('\n')[0]);
            StringAssert.Contains("ref: ${{ github.event.repository.default_branch }}", text);
        }
    }

    public class RepoInfoTests
    {
        [TestCase("https://github.com/owner/game.git", "https://github.com/owner/game", GitHost.GitHub)]
        [TestCase("git@github.com:owner/game.git", "https://github.com/owner/game", GitHost.GitHub)]
        [TestCase("https://user@git.example.test/team/game", "https://git.example.test/team/game", GitHost.Gitea)]
        [TestCase("ssh://git@git.example.test:2222/team/game.git", "https://git.example.test/team/game", GitHost.Gitea)]
        [TestCase("http://192.0.2.10:3000/team/game.git", "http://192.0.2.10:3000/team/game", GitHost.Gitea)]
        public void 送り先からリポジトリの場所を出す(string remote, string web, GitHost host)
        {
            Assert.IsTrue(RepoInfo.TryParseRemote(remote, out var w, out var h));
            Assert.AreEqual(web, w);
            Assert.AreEqual(host, h);
        }

        [Test]
        public void originを優先する()
        {
            var config = "[core]\n\tbare = false\n[remote \"backup\"]\n\turl = https://a.example.test/x/y\n[remote \"origin\"]\n\turl = git@github.com:owner/game.git\n";
            Assert.AreEqual("git@github.com:owner/game.git", RepoInfo.FindRemoteUrl(config));
        }

        [Test]
        public void 設定画面の場所()
        {
            var gh = new RepoInfo { Host = GitHost.GitHub, WebUrl = "https://github.com/owner/game" };
            Assert.AreEqual("https://github.com/owner/game/settings/secrets/actions/new", gh.SecretsUrl);
            var gt = new RepoInfo { Host = GitHost.Gitea, WebUrl = "https://git.example.test/team/game" };
            Assert.AreEqual("https://git.example.test/team/game/settings/actions/secrets", gt.SecretsUrl);
        }
    }

    public class SecretTextTests
    {
        [Test]
        public void 送り先とメンバーの形()
        {
            Assert.AreEqual("mine=https://a\nteam=https://b", SecretText.Urls(" https://a ", "https://b"));
            var members = new[]
            {
                new Member { login = "tanaka", name = "田中", discordId = "100000000000000001" },
                new Member { login = "sato", name = "", discordId = "100000000000000002" },
                new Member { login = "nobody", name = "x", discordId = "abc" },
            };
            Assert.AreEqual("tanaka\t田中\t100000000000000001\nsato\tsato\t100000000000000002", SecretText.Members(members));
        }

        [Test]
        public void Discordの番号を確かめる()
        {
            Assert.IsTrue(DiscordId.IsValid("100000000000000001"));
            Assert.IsFalse(DiscordId.IsValid("1234"));
            Assert.IsFalse(DiscordId.IsValid("10000000000000000a"));
            Assert.IsTrue(DiscordTester.LooksLikeWebhook("https://discord.com/api/webhooks/1/abc-DEF_1"));
            Assert.IsFalse(DiscordTester.LooksLikeWebhook("https://example.com/api/webhooks/1/abc"));
        }
    }
}
