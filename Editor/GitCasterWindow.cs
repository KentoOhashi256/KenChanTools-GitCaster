using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace KenChanTools.GitCaster
{
    /// <summary>GitCaster の画面。最初の設定（3つの手順）と、普段の画面（設定・送る出来事）。</summary>
    public sealed class GitCasterWindow : EditorWindow
    {
        const string StylePath = "Packages/com.kenchantools.gitcaster/Editor/GitCasterWindow.uss";
        const string WebhookHelpUrl = "https://support.discord.com/hc/ja/articles/228383668";
        const string UserIdHelpUrl = "https://support.discord.com/hc/ja/articles/206346498";

        enum Tab { Settings, Events }
        enum Filter { All, Mine, Team }

        string projectPath;
        RepoInfo repo;
        ProjectSettings settings;
        Tab tab;

        // 最初の設定の画面で、状態に合わせて変える物
        readonly List<Action> refreshers = new List<Action>();

        // 送る出来事
        EventTable table;
        TableIssue tableIssue;
        bool tableDirty;
        DateTime tableStamp;
        Filter filter;
        string search = "";
        EventRow selectedRow;

        [MenuItem("KenChanTools/GitCaster")]
        public static void Open()
        {
            var w = GetWindow<GitCasterWindow>();
            w.titleContent = new GUIContent("GitCaster");
            w.minSize = new Vector2(560, 480);
        }

        void OnEnable()
        {
            projectPath = Directory.GetCurrentDirectory();
            settings = LocalStore.LoadProject(projectPath);
        }

        public void CreateGUI() => Rebuild();

        void OnFocus()
        {
            // Excel で直された表を読み直す
            if (repo == null || table == null || tableDirty || !File.Exists(repo.TablePath)) return;
            if (File.GetLastWriteTimeUtc(repo.TablePath) == tableStamp) return;
            RepoWriter.SyncWorkflowIfTableChanged(repo, settings.runsOn);
            LoadTable();
            if (tab == Tab.Events) Rebuild();
        }

        void Save() => LocalStore.SaveProject(projectPath, settings);

        // ------------------------------------------------------------ 組み立て

        void Rebuild()
        {
            var root = rootVisualElement;
            root.Clear();
            refreshers.Clear();
            var style = AssetDatabase.LoadAssetAtPath<StyleSheet>(StylePath);
            if (style != null && !root.styleSheets.Contains(style)) root.styleSheets.Add(style);

            repo = RepoInfo.Detect(projectPath);
            var body = new VisualElement();
            body.AddToClassList("gc-root");
            root.Add(body);

            if (repo == null)
            {
                body.Add(Secondary("このプロジェクトは Git のリポジトリになっていません。GitHub か Gitea のリポジトリに入れてから開いてください。"));
                return;
            }
            if (repo.Host == GitHost.Unknown)
            {
                body.Add(Secondary("このリポジトリには送り先（remote）がありません。GitHub か Gitea に push してから開いてください。"));
                return;
            }

            if (!RepoWriter.IsInstalled(repo))
            {
                BuildSetup(body);
                RefreshAll();
                return;
            }

            BuildTabs(body);
            if (tab == Tab.Settings) BuildDaily(body);
            else BuildEvents(body);
            RefreshAll();
        }

        void RefreshAll()
        {
            foreach (var r in refreshers) r();
        }

        // ------------------------------------------------------------ 最初の設定

        bool Step1Done => settings.mineTested && settings.teamTested;
        bool Step2Done => settings.members.Count > 0 && settings.members.All(m => m.IsComplete);
        bool Step3Done => settings.urlsCopied && settings.membersCopied;

        void BuildSetup(VisualElement body)
        {
            var scroll = new ScrollView();
            scroll.AddToClassList("gc-scroll");
            body.Add(scroll);

            scroll.Add(Secondary($"このプロジェクト: {repo.HostName}"));

            // 1 送り先
            var step1 = Step(scroll, "1", "送り先", () => Step1Done, () => true);
            AddLink(step1.title, "URL の作り方", WebhookHelpUrl);
            AddUrlRow(step1.box, "自分の番（@あり）", true);
            AddUrlRow(step1.box, "チームの動き", false);

            // 2 メンバー
            var step2 = Step(scroll, "2", "メンバー", () => Step2Done, () => true);
            BuildMemberTable(step2.box);
            var note = Secondary("ユーザー名は GitHub・Gitea のアカウント名です");
            note.AddToClassList("gc-small");
            note.style.marginTop = 4;
            step2.box.Add(note);

            // 3 リポジトリに設定する
            var step3 = Step(scroll, "3", "リポジトリに設定する", () => Step3Done, () => Step1Done && Step2Done);
            foreach (var text in new[]
            {
                $"通知は、{repo.HostName} の上で動く自動処理が送ります。そのため、1 の送り先と 2 のメンバーを {repo.HostName} にも預けます。",
                "預けた値はリポジトリのファイルには入らず、保存した後は設定画面でも中身は見えません。",
                "ボタンを押すと中身がコピーされ、設定画面が開きます。名前を入れて貼り付け、保存します（2回）。",
            })
            {
                var line = Secondary(text);
                line.style.whiteSpace = WhiteSpace.Normal;
                line.style.marginBottom = 2;
                step3.box.Add(line);
            }
            AddCopyButton(step3.box, "送り先をコピーして設定画面を開く", SecretText.UrlsName,
                () => SecretText.Urls(settings.mineUrl, settings.teamUrl), () => settings.urlsCopied, v => settings.urlsCopied = v);
            AddCopyButton(step3.box, "メンバーをコピーして設定画面を開く", SecretText.MembersName,
                () => SecretText.Members(settings.members), () => settings.membersCopied, v => settings.membersCopied = v);
            if (repo.Host == GitHost.Gitea) AddRunnerField(step3.box);

            // 書く
            var footer = new VisualElement();
            footer.AddToClassList("gc-footer");
            var hint = Secondary("書いたファイルをコミットして push すると、最初の通知が届きます");
            hint.style.flexShrink = 1;
            footer.Add(hint);
            var write = new Button(WriteFiles) { text = "保存してファイルを書く" };
            write.AddToClassList("gc-primary");
            footer.Add(write);
            body.Add(footer);
            refreshers.Add(() => write.SetEnabled(Step1Done && Step2Done && Step3Done));
        }

        (VisualElement box, VisualElement title) Step(VisualElement parent, string number, string titleText, Func<bool> done, Func<bool> active)
        {
            var box = new VisualElement();
            box.AddToClassList("gc-step");
            var title = new VisualElement();
            title.AddToClassList("gc-step-title");
            var check = new Label("✓");
            check.AddToClassList("gc-check");
            title.Add(check);
            var label = new Label($"{number}  {titleText}");
            label.AddToClassList("gc-title");
            title.Add(label);
            box.Add(title);
            parent.Add(box);
            refreshers.Add(() =>
            {
                check.style.visibility = done() ? Visibility.Visible : Visibility.Hidden;
                bool on = active();
                box.EnableInClassList("gc-dim", !on);
                box.SetEnabled(on);
            });
            return (box, title);
        }

        void AddUrlRow(VisualElement parent, string labelText, bool mine)
        {
            var row = Row();
            var label = new Label(labelText);
            label.AddToClassList("gc-label");
            row.Add(label);
            var field = new TextField { value = mine ? settings.mineUrl : settings.teamUrl, isPasswordField = true, maskChar = '•' };
            field.AddToClassList("gc-field");
            field.tooltip = "Discord のチャンネルの設定 → 連携サービス → ウェブフック で作った URL を貼ります";
            row.Add(field);
            var status = new Label();
            status.AddToClassList("gc-status");
            var test = new Button { text = "試しに送る" };
            row.Add(test);
            row.Add(status);
            parent.Add(row);

            void ShowTested()
            {
                bool tested = mine ? settings.mineTested : settings.teamTested;
                status.text = tested ? "届きました" : "";
                status.EnableInClassList("gc-ok", tested);
                status.EnableInClassList("gc-error", false);
            }
            ShowTested();

            field.RegisterValueChangedCallback(e =>
            {
                if (mine) { settings.mineUrl = e.newValue.Trim(); settings.mineTested = false; }
                else { settings.teamUrl = e.newValue.Trim(); settings.teamTested = false; }
                settings.urlsCopied = false;
                Save();
                ShowTested();
                RefreshAll();
            });
            test.clicked += () =>
            {
                status.text = "送っています…";
                status.EnableInClassList("gc-ok", false);
                status.EnableInClassList("gc-error", false);
                DiscordTester.Send(mine ? settings.mineUrl : settings.teamUrl, labelText, (ok, message) =>
                {
                    if (mine) settings.mineTested = ok; else settings.teamTested = ok;
                    Save();
                    status.text = message;
                    status.EnableInClassList("gc-ok", ok);
                    status.EnableInClassList("gc-error", !ok);
                    RefreshAll();
                });
            };
        }

        void BuildMemberTable(VisualElement parent)
        {
            var tableBox = new VisualElement();
            tableBox.AddToClassList("gc-table");
            parent.Add(tableBox);

            var head = new VisualElement();
            head.AddToClassList("gc-table-head");
            head.Add(Col(new Label("ユーザー名"), "gc-col-login"));
            head.Add(Col(new Label("呼び名"), "gc-col-name"));
            var idHead = new VisualElement();
            idHead.style.flexDirection = FlexDirection.Row;
            idHead.Add(new Label("Discord の番号"));
            AddLink(idHead, "調べ方", UserIdHelpUrl);
            head.Add(Col(idHead, "gc-col-id"));
            var spacer = new VisualElement();
            spacer.style.width = 26;
            head.Add(spacer);
            tableBox.Add(head);

            var rows = new VisualElement();
            tableBox.Add(rows);

            void Draw()
            {
                rows.Clear();
                foreach (var m in settings.members.ToList())
                {
                    var r = new VisualElement();
                    r.AddToClassList("gc-table-row");
                    var login = Col(new TextField { value = m.login }, "gc-col-login");
                    var name = Col(new TextField { value = m.name }, "gc-col-name");
                    var id = Col(new TextField { value = m.discordId }, "gc-col-id");
                    void Validate() => id.EnableInClassList("gc-invalid", m.discordId.Length > 0 && !DiscordId.IsValid(m.discordId));
                    Validate();
                    ((TextField)login).RegisterValueChangedCallback(e => { m.login = e.newValue.Trim(); MembersChanged(); });
                    ((TextField)name).RegisterValueChangedCallback(e => { m.name = e.newValue.Trim(); MembersChanged(); });
                    ((TextField)id).RegisterValueChangedCallback(e => { m.discordId = e.newValue.Trim(); Validate(); MembersChanged(); });
                    var remove = new Button(() => { settings.members.Remove(m); MembersChanged(); Draw(); }) { text = "×", tooltip = "この人を外す" };
                    remove.AddToClassList("gc-remove");
                    r.Add(login); r.Add(name); r.Add(id); r.Add(remove);
                    rows.Add(r);
                }
            }
            Draw();

            var buttons = new VisualElement();
            buttons.AddToClassList("gc-buttons");
            buttons.Add(new Button(() => { settings.members.Add(new Member()); MembersChanged(); Draw(); }) { text = "＋ 1人足す" });
            buttons.Add(new Button(() => PickKnownMember(Draw)) { text = "前のプロジェクトから選ぶ" });
            parent.Add(buttons);
        }

        void PickKnownMember(Action redraw)
        {
            var menu = new GenericMenu();
            var known = LocalStore.KnownMembers()
                .Where(k => !settings.members.Any(m => string.Equals(m.login, k.login, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(k => k.name).ToList();
            if (known.Count == 0) menu.AddDisabledItem(new GUIContent("まだ選べる人がいません"));
            foreach (var k in known)
            {
                var copy = k.Clone();
                menu.AddItem(new GUIContent($"{copy.name}（{copy.login}）"), false, () =>
                {
                    settings.members.Add(copy);
                    MembersChanged();
                    redraw();
                });
            }
            menu.ShowAsContext();
        }

        void MembersChanged()
        {
            settings.membersCopied = false;
            Save();
            RefreshAll();
        }

        void AddCopyButton(VisualElement parent, string text, string secretName, Func<string> value, Func<bool> copied, Action<bool> setCopied)
        {
            var button = new Button { text = text };
            button.AddToClassList("gc-wide-button");
            parent.Add(button);
            var help = new VisualElement();
            help.AddToClassList("gc-hint");
            // 名前と値は1つのクリップボードを取り合うので、どちらもここからコピーし直せるようにする
            var line = Row();
            line.style.marginTop = 0;
            line.Add(Secondary("名前の欄に"));
            var nameField = new TextField { value = secretName, isReadOnly = true };
            nameField.style.width = 170;
            line.Add(nameField);
            line.Add(new Button(() => EditorGUIUtility.systemCopyBuffer = secretName) { text = "名前をコピー" });
            help.Add(line);
            var line2 = Row();
            line2.Add(Secondary("値の欄に貼り付けて保存します。値はコピー済みです"));
            line2.Add(new Button(() => EditorGUIUtility.systemCopyBuffer = value()) { text = "値をもう一度コピー" });
            help.Add(line2);
            parent.Add(help);
            refreshers.Add(() =>
            {
                button.text = copied() ? text + "　✓" : text;
                help.style.display = copied() ? DisplayStyle.Flex : DisplayStyle.None;
            });
            button.clicked += () =>
            {
                EditorGUIUtility.systemCopyBuffer = value();
                Application.OpenURL(repo.SecretsUrl);
                setCopied(true);
                Save();
                RefreshAll();
            };
        }

        // 普段の画面の「貼り直す」の1行。押した後だけ、名前と、値をコピーし直すボタンを出す
        void AddRepasteLine(VisualElement parent, string idleText, string changedText, string buttonText, string secretName,
            Func<string> value, Func<bool> copied, Action<bool> setCopied)
        {
            var line = Row();
            line.style.marginTop = 10;
            var text = Secondary("");
            line.Add(text);
            bool copiedNow = false;
            var button = new Button(() =>
            {
                EditorGUIUtility.systemCopyBuffer = value();
                Application.OpenURL(repo.SecretsUrl);
                setCopied(true);
                copiedNow = true;
                Save();
                RefreshAll();
            }) { text = buttonText };
            line.Add(button);
            parent.Add(line);
            var hint = Row();
            hint.AddToClassList("gc-hint");
            hint.Add(Secondary($"名前は {secretName}。値の欄に貼り付けて保存します"));
            hint.Add(new Button(() => EditorGUIUtility.systemCopyBuffer = secretName) { text = "名前をコピー" });
            hint.Add(new Button(() => EditorGUIUtility.systemCopyBuffer = value()) { text = "値をもう一度コピー" });
            parent.Add(hint);
            refreshers.Add(() =>
            {
                text.text = copied() ? idleText : changedText;
                text.EnableInClassList("gc-error", !copied());
                button.text = copiedNow ? buttonText + "　✓" : buttonText;
                hint.style.display = copiedNow ? DisplayStyle.Flex : DisplayStyle.None;
            });
        }

        void AddRunnerField(VisualElement parent)
        {
            var row = Row();
            row.style.marginTop = 10;
            var label = new Label("動かす機械");
            label.AddToClassList("gc-label");
            row.Add(label);
            var field = new TextField { value = string.IsNullOrEmpty(settings.runsOn) ? "ubuntu-latest" : settings.runsOn };
            field.AddToClassList("gc-field");
            field.tooltip = "Gitea の自動処理を動かす機械（runner）のラベル。通知だけの受け口を足したら、そのラベルを入れます";
            field.RegisterValueChangedCallback(e => { settings.runsOn = e.newValue.Trim(); Save(); });
            // もうファイルを書いてあるなら、欄を離れたときに自動処理のファイルにも入れる
            string written = settings.runsOn;
            field.RegisterCallback<FocusOutEvent>(_ =>
            {
                if (settings.runsOn == written) return;
                if (RepoWriter.RewriteWorkflow(repo, settings.runsOn))
                {
                    written = settings.runsOn;
                    ShowNotification(new GUIContent("自動処理のファイルを書き直しました。コミットして push してください"));
                }
            });
            row.Add(field);
            parent.Add(row);
        }

        void WriteFiles()
        {
            var tableToWrite = RepoWriter.LoadTable(repo, out var issue);
            if (issue != TableIssue.None) tableToWrite = RepoWriter.DefaultTable();
            var written = RepoWriter.WriteAll(repo, tableToWrite, settings.runsOn);
            Save();
            EditorUtility.DisplayDialog("GitCaster",
                "ファイルを書きました。\n\n" + string.Join("\n", written) +
                "\n\nこの3つをコミットして、標準のブランチへ push してください。その push が最初の通知になります。", "OK");
            tab = Tab.Settings;
            Rebuild();
        }

        // ------------------------------------------------------------ 普段の画面

        void BuildTabs(VisualElement body)
        {
            var bar = new VisualElement();
            bar.AddToClassList("gc-tabs");
            foreach (var (t, label) in new[] { (Tab.Settings, "設定"), (Tab.Events, "送る出来事") })
            {
                var b = new Button(() =>
                {
                    if (tab == t) return;
                    if (tab == Tab.Events && tableDirty && !AskDiscard()) return;
                    tab = t;
                    Rebuild();
                }) { text = label };
                b.AddToClassList("gc-tab");
                b.EnableInClassList("gc-tab--selected", tab == t);
                bar.Add(b);
            }
            body.Add(bar);
        }

        bool AskDiscard()
        {
            if (!EditorUtility.DisplayDialog("GitCaster", "送る出来事の変更を保存していません。捨てますか？", "捨てる", "戻る")) return false;
            tableDirty = false;
            table = null;
            return true;
        }

        void BuildDaily(VisualElement body)
        {
            if (RepoWriter.NeedsUpdate(repo))
            {
                var notice = new VisualElement();
                notice.AddToClassList("gc-notice");
                notice.Add(new Label("パッケージが新しくなりました。"));
                notice.Add(new Button(() =>
                {
                    try
                    {
                        int added = RepoWriter.Update(repo, settings.runsOn);
                        EditorUtility.DisplayDialog("GitCaster",
                            "ファイルを新しくしました。" + (added > 0 ? $"\n出来事の表に、新しい出来事を{added}行足しました（初めは送らない行もあります）。" : "") +
                            "\n\nコミットして push してください。", "OK");
                    }
                    catch (InvalidOperationException)
                    {
                        EditorUtility.DisplayDialog("GitCaster", "出来事の表を読めませんでした。「送る出来事」のタブで直してから、もう一度押してください。", "OK");
                    }
                    Rebuild();
                }) { text = "ファイルを新しくする" });
                body.Add(notice);
            }

            var scroll = new ScrollView();
            scroll.AddToClassList("gc-scroll");
            body.Add(scroll);

            scroll.Add(SectionTitle($"送り先（{repo.HostName}）"));
            if (string.IsNullOrEmpty(settings.mineUrl) && string.IsNullOrEmpty(settings.teamUrl))
            {
                var none = Secondary("この PC には送り先が残っていません。入れ直すと、試したり貼り直したりできます。");
                none.AddToClassList("gc-small");
                scroll.Add(none);
            }
            AddUrlRow(scroll, "自分の番（@あり）", true);
            AddUrlRow(scroll, "チームの動き", false);
            // 送り先はいつでも貼り直せるようにする（変えて、まだ貼り直していないときだけ目立たせる）
            AddRepasteLine(scroll, "送り先を変えたら、送り先を貼り直します", "送り先が変わりました。試しに送ってから貼り直してください",
                "送り先をコピーして設定画面を開く", SecretText.UrlsName,
                () => SecretText.Urls(settings.mineUrl, settings.teamUrl), () => settings.urlsCopied, v => settings.urlsCopied = v);

            var membersTitle = SectionTitle("");
            scroll.Add(membersTitle);
            var list = new VisualElement();
            scroll.Add(list);
            var addBox = new VisualElement();
            scroll.Add(addBox);

            void DrawMembers()
            {
                membersTitle.text = $"メンバー（{settings.members.Count(m => m.IsComplete)}人）";
                list.Clear();
                foreach (var m in settings.members.ToList())
                {
                    var line = new VisualElement();
                    line.AddToClassList("gc-member-line");
                    var text = new Label(m.IsComplete ? $"{(string.IsNullOrEmpty(m.name) ? m.login : m.name)}（{m.login}）" : $"{m.login}（入れ途中）");
                    line.Add(text);
                    var remove = new Button(() =>
                    {
                        if (!EditorUtility.DisplayDialog("GitCaster", $"{m.name}（{m.login}）を外しますか？", "外す", "やめる")) return;
                        settings.members.Remove(m);
                        MembersChanged();
                        DrawMembers();
                    }) { text = "×", tooltip = "この人を外す" };
                    remove.AddToClassList("gc-remove");
                    line.Add(remove);
                    list.Add(line);
                }
            }
            DrawMembers();

            void ShowAdd()
            {
                addBox.Clear();
                var buttons = new VisualElement();
                buttons.AddToClassList("gc-buttons");
                buttons.Add(new Button(ShowAddForm) { text = "＋ 1人足す" });
                buttons.Add(new Button(() => PickKnownMember(DrawMembers)) { text = "前のプロジェクトから選ぶ" });
                addBox.Add(buttons);
            }

            void ShowAddForm()
            {
                addBox.Clear();
                var m = new Member();
                var r = new VisualElement();
                r.AddToClassList("gc-table-row");
                var login = new TextField { label = "" };
                var name = new TextField();
                var id = new TextField();
                login.textEdition.placeholder = "ユーザー名";
                name.textEdition.placeholder = "呼び名";
                id.textEdition.placeholder = "Discord の番号";
                r.Add(Col(login, "gc-col-login")); r.Add(Col(name, "gc-col-name")); r.Add(Col(id, "gc-col-id"));
                var add = new Button(() =>
                {
                    m.login = login.value.Trim(); m.name = name.value.Trim(); m.discordId = id.value.Trim();
                    if (!m.IsComplete) { id.EnableInClassList("gc-invalid", true); return; }
                    settings.members.Add(m);
                    MembersChanged();
                    DrawMembers();
                    ShowAdd();
                }) { text = "足す" };
                r.Add(add);
                r.Add(new Button(ShowAdd) { text = "やめる" });
                addBox.Add(r);
                login.Focus();
            }
            ShowAdd();

            AddRepasteLine(scroll, "人を足したら、メンバーを貼り直します", "メンバーが変わりました。貼り直してください",
                "メンバーをコピーして設定画面を開く", SecretText.MembersName,
                () => SecretText.Members(settings.members), () => settings.membersCopied, v => settings.membersCopied = v);

            if (repo.Host == GitHost.Gitea) AddRunnerField(scroll);
        }

        // ------------------------------------------------------------ 送る出来事

        void LoadTable()
        {
            table = RepoWriter.LoadTable(repo, out tableIssue);
            tableStamp = File.Exists(repo.TablePath) ? File.GetLastWriteTimeUtc(repo.TablePath) : default;
            tableDirty = false;
        }

        void BuildEvents(VisualElement body)
        {
            if (table == null) LoadTable();

            if (tableIssue != TableIssue.None)
            {
                body.Add(new HelpBox(tableIssue == TableIssue.WrongEncoding
                    ? "出来事の表の文字の形式が違います（Excel の古い CSV の形式で保存されたようです）。Excel で開き、「名前を付けて保存」で「CSV UTF-8（コンマ区切り）」を選んで保存し直してください。"
                    : "出来事の表の見出しが足りません。", HelpBoxMessageType.Warning));
                var buttons = new VisualElement();
                buttons.AddToClassList("gc-buttons");
                buttons.Add(new Button(() => EditorUtility.OpenWithDefaultApp(repo.TablePath)) { text = "Excel で開く" });
                buttons.Add(new Button(() =>
                {
                    if (!EditorUtility.DisplayDialog("GitCaster", "出来事の表を初めの表に戻します。直した文面は消えます。", "戻す", "やめる")) return;
                    RepoWriter.WriteTable(repo, RepoWriter.DefaultTable(), settings.runsOn);
                    LoadTable();
                    Rebuild();
                }) { text = "初めの表に戻す" });
                body.Add(buttons);
                return;
            }

            // 絞り込み・さがす・Excel
            var toolbar = new VisualElement();
            toolbar.AddToClassList("gc-toolbar");
            foreach (var (f, label) in new[] { (Filter.All, "すべて"), (Filter.Mine, "自分の番"), (Filter.Team, "チームの動き") })
            {
                var b = new Button(() => { filter = f; Rebuild(); }) { text = label };
                b.AddToClassList("gc-filter");
                b.EnableInClassList("gc-filter--selected", filter == f);
                toolbar.Add(b);
            }
            var searchField = new ToolbarSearchField { value = search };
            searchField.AddToClassList("gc-search");
            toolbar.Add(searchField);
            toolbar.Add(new Button(() =>
            {
                if (tableDirty && EditorUtility.DisplayDialog("GitCaster", "保存していない変更があります。保存してから Excel で開きますか？", "保存して開く", "やめる"))
                    SaveTable();
                if (!tableDirty) EditorUtility.OpenWithDefaultApp(repo.TablePath);
            }) { text = "Excel で開く" });
            body.Add(toolbar);

            var scroll = new ScrollView();
            scroll.AddToClassList("gc-scroll");
            body.Add(scroll);

            var preview = new VisualElement();
            preview.AddToClassList("gc-preview");
            var tag = new Label("見本");
            tag.AddToClassList("gc-preview-tag");
            preview.Add(tag);
            var previewText = new Label();
            previewText.AddToClassList("gc-preview-text");
            preview.Add(previewText);
            body.Add(preview);

            var footer = new VisualElement();
            footer.AddToClassList("gc-footer");
            footer.style.justifyContent = Justify.SpaceBetween;
            var count = Secondary("");
            footer.Add(count);
            var save = new Button(SaveTable) { text = "保存" };
            save.AddToClassList("gc-primary");
            footer.Add(save);
            body.Add(footer);

            var available = table.Rows.Where(r => r.IsAvailableOn(repo.Host)).ToList();
            var rowViews = new List<(EventRow row, VisualElement view)>();
            var groupViews = new List<(Label header, List<VisualElement> rows)>();

            void UpdateFooter()
            {
                count.text = $"送る {available.Count(r => r.Send)} / {available.Count}";
                save.SetEnabled(tableDirty);
            }

            void ShowPreview()
            {
                previewText.text = selectedRow == null ? "行を選ぶと、届く文の見本が出ます" : Preview.Render(selectedRow);
                foreach (var (row, view) in rowViews) view.EnableInClassList("gc-event-row--selected", row == selectedRow);
            }

            void ApplySearch()
            {
                var q = search.Trim();
                foreach (var (row, view) in rowViews)
                {
                    bool show = q.Length == 0 || row.DisplayName.Contains(q) || row.Text.Contains(q);
                    view.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
                }
                foreach (var (header, rows) in groupViews)
                    header.style.display = rows.Any(v => v.style.display != DisplayStyle.None) ? DisplayStyle.Flex : DisplayStyle.None;
            }

            string currentGroup = null;
            List<VisualElement> currentRows = null;
            foreach (var row in available)
            {
                if (filter == Filter.Mine && !row.IsMine) continue;
                if (filter == Filter.Team && row.IsMine) continue;
                var group = Groups.Of(row);
                if (group != currentGroup)
                {
                    currentGroup = group;
                    var header = new Label(group);
                    header.AddToClassList("gc-group");
                    scroll.Add(header);
                    currentRows = new List<VisualElement>();
                    groupViews.Add((header, currentRows));
                }

                var view = new VisualElement();
                view.AddToClassList("gc-event-row");
                var toggle = new Toggle { value = row.Send };
                var name = new Label(row.DisplayName);
                name.AddToClassList("gc-event-name");
                var text = new TextField { value = row.Text };
                text.AddToClassList("gc-event-text");
                view.Add(toggle); view.Add(name); view.Add(text);
                view.EnableInClassList("gc-dim", !row.Send);

                toggle.RegisterValueChangedCallback(e =>
                {
                    row.Send = e.newValue;
                    view.EnableInClassList("gc-dim", !row.Send);
                    tableDirty = true;
                    UpdateFooter();
                });
                text.RegisterValueChangedCallback(e =>
                {
                    row.Text = e.newValue;
                    tableDirty = true;
                    selectedRow = row;
                    ShowPreview();
                    UpdateFooter();
                });
                void Select() { selectedRow = row; ShowPreview(); }
                text.RegisterCallback<FocusInEvent>(_ => Select());
                view.RegisterCallback<PointerDownEvent>(_ => Select());

                scroll.Add(view);
                currentRows.Add(view);
                rowViews.Add((row, view));
            }

            searchField.RegisterValueChangedCallback(e => { search = e.newValue ?? ""; ApplySearch(); });
            ApplySearch();
            ShowPreview();
            UpdateFooter();
        }

        void SaveTable()
        {
            RepoWriter.WriteTable(repo, table, settings.runsOn);
            tableStamp = File.GetLastWriteTimeUtc(repo.TablePath);
            tableDirty = false;
            Rebuild();
            ShowNotification(new GUIContent("保存しました。コミットして push すると変わります"));
        }

        // ------------------------------------------------------------ 小さな部品

        static VisualElement Row()
        {
            var r = new VisualElement();
            r.AddToClassList("gc-row");
            return r;
        }

        static Label Secondary(string text)
        {
            var l = new Label(text);
            l.AddToClassList("gc-secondary");
            l.style.whiteSpace = WhiteSpace.Normal;
            return l;
        }

        static Label SectionTitle(string text)
        {
            var l = new Label(text);
            l.AddToClassList("gc-section-title");
            return l;
        }

        static T Col<T>(T e, string cls) where T : VisualElement
        {
            e.AddToClassList(cls);
            return e;
        }

        static void AddLink(VisualElement parent, string text, string url)
        {
            var link = new Label(text);
            link.AddToClassList("gc-link");
            link.RegisterCallback<ClickEvent>(_ => Application.OpenURL(url));
            parent.Add(link);
        }
    }

    /// <summary>送る出来事の表の、見出しのまとまり。</summary>
    static class Groups
    {
        public static string Of(EventRow row)
        {
            if (row.IsMine) return "自分の番";
            var ev = row.Id.Split('.', ':')[0];
            switch (ev)
            {
                case "push": case "create": case "delete": case "commit_comment": return "コミット・ブランチ・タグ";
                case "pull_request": case "merge_group": return "PR";
                case "pull_request_review": case "pull_request_review_comment": case "pull_request_review_thread": return "レビュー";
                case "issues": case "issue_comment": case "sub_issues": return "Issue";
                case "workflow_run": case "check_run": case "check_suite": case "status": case "repository_dispatch": return "自動処理・チェック";
                case "release": case "registry_package": case "deployment": case "deployment_status": case "page_build": return "リリース・配置";
                case "milestone": case "label": return "マイルストーン・ラベル";
                case "gollum": return "Wiki";
                case "discussion": case "discussion_comment": return "話題";
                default: return "リポジトリ";
            }
        }
    }

    /// <summary>文面の見本。作り物の値で埋める。</summary>
    static class Preview
    {
        static readonly Dictionary<string, string> Sample = new Dictionary<string, string>
        {
            ["人"] = "田中", ["番号"] = "#12", ["件名"] = "ジャンプの高さを調整", ["本文"] = "これで大丈夫かな？",
            ["ブランチ"] = "develop", ["件数"] = "3", ["タグ"] = "v1.0", ["相手"] = "佐藤", ["チーム"] = "デザイン",
            ["ラベル"] = "バグ", ["マイルストーン"] = "体験版", ["処理"] = "Windows ビルド", ["結果"] = "neutral",
            ["チェック"] = "テスト", ["コミット"] = "a1b2c3d", ["名前"] = "v1.0", ["環境"] = "本番", ["移動先"] = "team/other",
            ["種類"] = "バグ", ["項目"] = "優先度", ["状態"] = "進行中", ["合図"] = "deploy",
        };

        public static string Render(EventRow row)
        {
            var text = System.Text.RegularExpressions.Regex.Replace(row.Text, "\\{([^{}]+)\\}",
                m => Sample.TryGetValue(m.Groups[1].Value, out var v) ? v : "");
            return row.IsMine ? "@佐藤 " + text : text;
        }
    }
}
