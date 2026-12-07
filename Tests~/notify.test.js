'use strict';
// 送るプログラムのテスト。node --test で動かす。名前・番号・URL は全部作り物。
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const path = require('path');
const N = require('../Templates~/notify.js');

const TABLE_TEXT = fs.readFileSync(path.join(__dirname, '../Templates~/events.csv'), 'utf8');
const TABLE = N.loadTable(TABLE_TEXT).table;

const MEMBERS = [
  ['tanaka', '田中', '100000000000000001'],
  ['sato', '佐藤', '100000000000000002'],
  ['suzuki', '鈴木', '100000000000000003'],
];
const MEMBERS_TEXT = MEMBERS.map((m) => m.join('\t')).join('\n');
const URLS = { mine: 'https://discord.example/api/webhooks/1/secret-mine', team: 'https://discord.example/api/webhooks/2/secret-team' };
const URLS_TEXT = `mine=${URLS.mine}\nteam=${URLS.team}`;
const id = (l) => MEMBERS.find((m) => m[0] === l)[2];

function ctxFor(event, payload) {
  const byLogin = new Map(MEMBERS.map(([login, name, i]) => [login, { login, name, id: i }]));
  return {
    event, payload, repo: 'owner/game', api: 'https://api.example', token: 't', workflow: 'GitCaster',
    member: (l) => byLogin.get(String(l).toLowerCase()),
    displayName: (l) => (byLogin.get(String(l).toLowerCase()) || {}).name || l,
  };
}

function fakeApi(over = {}) {
  return {
    reviews: async () => over.reviews || [],
    comments: async () => over.comments || [],
    participants: over.participants || (async (item) => [item.user && item.user.login].filter(Boolean)),
    isMergeCommit: async () => !!over.merge,
    issue: async () => over.issue || null,
  };
}

async function messages(event, payload, api = fakeApi(), table = TABLE) {
  const ctx = ctxFor(event, payload);
  const r = await N.analyze(ctx, api);
  if (r.skipReason) return { skip: r.skipReason, list: [] };
  return { list: N.buildMessages(r, table, ctx), result: r };
}

const user = (login) => ({ login });
const issue = (n, over = {}) => ({ number: n, title: 'ジャンプの高さを調整', html_url: `https://git.example/owner/game/issues/${n}`, user: user('tanaka'), created_at: '2026-01-01T00:00:00Z', updated_at: '2026-01-02T00:00:00Z', ...over });

// ---------------------------------------------------------------- 表

test('出来事の表: 見出し・BOM・引用符を読める', () => {
  const t = N.loadTable('﻿番号,送る,チャンネル,出来事,文面\r\na,送る,自分の番,x,"こんにちは, ""世界"""\r\nb,送らない,チームの動き,y,z\r\n').table;
  assert.equal(t.get('a').text, 'こんにちは, "世界"');
  assert.equal(t.get('a').channel, 'mine');
  assert.equal(t.get('b').send, false);
});

test('出来事の表: 文字の形式が違うと知らせる', () => {
  const r = N.loadTable('番号,送る,チャンネル,出来事,文面\na,送る,自分の番,x,�\n');
  assert.equal(r.warnings.length, 1);
});

test('出来事の表: 初めの表の番号は重ならず、自分の番は16行', () => {
  const rows = N.parseCsv(TABLE_TEXT.slice(1)).slice(1);
  const ids = rows.map((r) => r[0]);
  assert.equal(new Set(ids).size, ids.length);
  assert.equal(rows.filter((r) => r[2] === '自分の番').length, 16);
});

// ---------------------------------------------------------------- push

test('push: 1件のコミット', async () => {
  const { list } = await messages('push', { ref: 'refs/heads/develop', before: 'a1', after: 'b2', sender: user('suzuki'), commits: [{ message: '敵の速さを修正\n\n詳しく' }], head_commit: { message: '敵の速さを修正\n\n詳しく' } });
  assert.equal(list.length, 1);
  assert.equal(list[0].text, '📚 鈴木さんが develop にコミットしたよ: 敵の速さを修正');
});

test('push: 何件か', async () => {
  const { list } = await messages('push', { ref: 'refs/heads/develop', before: 'a1', after: 'b2', sender: user('suzuki'), total_commits: 3, commits: [{}, {}, { message: '敵の速さを修正' }], head_commit: { message: '敵の速さを修正' } });
  assert.equal(list[0].text, '📚 鈴木さんが develop に3件コミットしたよ: 敵の速さを修正 ほか');
});

test('push: タグ・ブランチを消した push・マージのコミットは送らない', async () => {
  assert.ok((await messages('push', { ref: 'refs/tags/v1', sender: user('suzuki') })).skip);
  assert.ok((await messages('push', { ref: 'refs/heads/x', before: 'a', after: '0000000', deleted: true, sender: user('suzuki') })).skip);
  assert.ok((await messages('push', { ref: 'refs/heads/main', before: 'a', after: 'b', sender: user('suzuki'), commits: [{}] }, fakeApi({ merge: true }))).skip);
});

test('push: 強制の push は「上書きしたよ」だけ', async () => {
  const { list } = await messages('push', { ref: 'refs/heads/develop', before: 'a', after: 'b', forced: true, sender: user('suzuki'), commits: [{}] });
  assert.deepEqual(list.map((m) => m.id), ['push:forced']);
});

// ---------------------------------------------------------------- PR

test('PR を作ると同時にレビューを頼んだら、動きは「作ったよ」だけで、頼まれた人に @', async () => {
  const pr = issue(12, { created_at: '2026-01-01T00:00:00Z', updated_at: '2026-01-01T00:00:05Z', base: { ref: 'develop' } });
  const opened = await messages('pull_request_target', { action: 'opened', pull_request: pr, sender: user('tanaka') });
  assert.deepEqual(opened.list.map((m) => m.id), ['pull_request.opened:normal']);
  const req = await messages('pull_request_target', { action: 'review_requested', pull_request: pr, requested_reviewer: user('sato'), sender: user('tanaka') });
  assert.deepEqual(req.list.map((m) => m.id), ['mine.review_requested']);
  assert.equal(req.list[0].text, `<@${id('sato')}> 👀 レビューお願い！ [#12](https://git.example/owner/game/issues/12) ジャンプの高さを調整`);
  assert.deepEqual(req.list[0].users, [id('sato')]);
});

test('後からレビューを頼んだら、動きにも出す', async () => {
  const pr = issue(12, { base: { ref: 'develop' } });
  const req = await messages('pull_request', { action: 'review_requested', pull_request: pr, requested_reviewer: user('sato'), sender: user('tanaka') });
  assert.deepEqual(req.list.map((m) => m.id), ['pull_request.review_requested:user', 'mine.review_requested']);
});

test('マージは「マージされたよ」。作った本人がマージしたら @ は付けない', async () => {
  const pr = issue(12, { merged: true, base: { ref: 'develop' } });
  const self = await messages('pull_request', { action: 'closed', pull_request: pr, sender: user('tanaka') });
  assert.deepEqual(self.list.map((m) => m.id), ['pull_request.closed:merged']);
});

test('修正を頼んだ PR にコミットが足されたら、頼んだ人に（初めは送らない行なので、送るにして確かめる）', async () => {
  const table = new Map(TABLE);
  table.set('mine.fixed_after_changes', { ...TABLE.get('mine.fixed_after_changes'), send: true });
  const pr = issue(12, { base: { ref: 'develop' } });
  const api = fakeApi({ reviews: [{ user: user('sato'), state: 'CHANGES_REQUESTED' }, { user: user('suzuki'), state: 'CHANGES_REQUESTED' }, { user: user('suzuki'), state: 'APPROVED' }] });
  const { list } = await messages('pull_request', { action: 'synchronize', pull_request: pr, sender: user('tanaka') }, api, table);
  const fix = list.find((m) => m.id === 'mine.fixed_after_changes');
  assert.deepEqual(fix.users, [id('sato')]);
});

// ---------------------------------------------------------------- レビュー

test('レビュー: 承認・修正依頼・コメントだけ', async () => {
  const pr = issue(12);
  for (const [state, team, mine] of [['approved', 'approved', 'mine.approved'], ['changes_requested', 'changes_requested', 'mine.changes_requested'], ['commented', 'commented', 'mine.reviewed']]) {
    const { list } = await messages('pull_request_review', { action: 'submitted', pull_request: pr, review: { state, body: '' }, sender: user('sato') });
    assert.deepEqual(list.map((m) => m.id), [`pull_request_review.submitted:${team}`, mine]);
  }
});

test('Gitea のコメントだけのレビューは、レビューとして扱う', async () => {
  const { list } = await messages('pull_request_review_comment', { action: 'reviewed', pull_request: issue(12), review: { type: 'pull_request_review_comment', content: 'よさそう' }, sender: user('sato') });
  assert.deepEqual(list.map((m) => m.id), ['pull_request_review.submitted:commented', 'mine.reviewed']);
});

test('Gitea のラベルの付け外し（label_updated）と、相手の書かれない担当', async () => {
  const table = new Map(TABLE);
  for (const k of ['issues.labeled', 'issues.unlabeled:one', 'issues.assigned']) table.set(k, { ...TABLE.get(k), send: true });
  const label = { id: 1, name: 'バグ' };
  const add = await messages('issues', { action: 'label_updated', issue: issue(7), changes: { added_labels: [label], removed_labels: null }, sender: user('tanaka') }, fakeApi(), table);
  assert.deepEqual(add.list.map((m) => m.id), ['issues.labeled']);
  assert.match(add.list[0].text, /「バグ」が付いたよ/);
  const remove = await messages('issues', { action: 'label_updated', issue: issue(7), changes: { added_labels: null, removed_labels: [label] }, sender: user('tanaka') }, fakeApi(), table);
  assert.deepEqual(remove.list.map((m) => m.id), ['issues.unlabeled:one']);
  assert.match(remove.list[0].text, /「バグ」が外れたよ/);
  // 作ると同時に付けたラベルは「作ったよ」に含める
  const atCreate = await messages('issues', { action: 'label_updated', issue: issue(7, { updated_at: '2026-01-01T00:00:01Z' }), changes: { added_labels: [label] }, sender: user('tanaka') }, fakeApi(), table);
  assert.deepEqual(atCreate.list, []);

  const assigned = await messages('issues', { action: 'assigned', issue: issue(7, { assignees: [user('sato')], assignee: user('sato') }), sender: user('tanaka') }, fakeApi(), table);
  assert.deepEqual(assigned.list.map((m) => m.id), ['issues.assigned', 'mine.issue_assigned']);
  assert.match(assigned.list[0].text, /担当が 佐藤さんになったよ/);
  assert.deepEqual(assigned.list[1].users, [id('sato')]);
  // 外した相手は分からないので、名前の抜けた行は送らない
  const unassigned = await messages('issues', { action: 'unassigned', issue: issue(7, { assignees: [] }), sender: user('tanaka') }, fakeApi(), table);
  assert.ok(unassigned.skip);
});

test('コードの行へのコメントはレビューにまとめ、返信だけ会話として送る', async () => {
  assert.ok((await messages('pull_request_review_comment', { action: 'created', pull_request: issue(12), comment: { body: 'ここ' }, sender: user('sato') })).skip);
  const api = fakeApi({ participants: async () => ['tanaka', 'sato'] });
  const { list } = await messages('pull_request_review_comment', { action: 'created', pull_request: issue(12), comment: { body: '直した', in_reply_to_id: 1 }, sender: user('tanaka') }, api);
  // 動きの行（コードにコメントしたよ）は初めは送らない
  assert.deepEqual(list.map((m) => m.id), ['mine.comment']);
  assert.deepEqual(list[0].users, [id('sato')]);
});

test('コメント付きで閉じたら、「完了したよ」の1行にコメントを付ける', async () => {
  const is = issue(3, { state: 'closed', state_reason: 'completed', closed_at: '2026-01-02T00:00:04Z', updated_at: '2026-01-02T00:00:04Z' });
  const comments = [{ user: user('sato'), body: '前のコメント', created_at: '2026-01-01T00:00:00Z' }, { user: user('tanaka'), body: '直しました', created_at: '2026-01-02T00:00:03Z' }];
  const closed = await messages('issues', { action: 'closed', issue: is, sender: user('tanaka') }, fakeApi({ comments }));
  assert.equal(closed.list[0].id, 'issues.closed:completed');
  assert.equal(closed.list[0].text, '☑️ [#3](https://git.example/owner/game/issues/3) が完了したよ！ ジャンプの高さを調整\n> 直しました');

  // 同じ操作のコメントの出来事では、動きの行を出さない（呼ばれた人への @ は出す）
  const comment = { body: '@sato 直しました', created_at: '2026-01-02T00:00:03Z' };
  const api = fakeApi({ issue: { state: 'closed', state_reason: 'completed', closed_at: '2026-01-02T00:00:04Z' } });
  const c = await messages('issue_comment', { action: 'created', issue: issue(3, { state: 'open' }), comment, sender: user('tanaka') }, api);
  assert.deepEqual(c.list.map((m) => m.id), ['mine.mentioned']);

  // GitHub は、閉じた後の中身でコメントの出来事を送ってくることがある
  const late = await messages('issue_comment', { action: 'created', issue: issue(3, { state: 'closed' }), comment: { body: 'x', created_at: '2026-01-02T00:00:03Z' }, sender: user('tanaka') }, api);
  assert.deepEqual(late.list, []);
  assert.equal(late.result.foldInto, 'issues.closed:completed');

  // 閉じた後のコメント、ほかの人が閉じた直後のコメントは、別の行のまま
  const after = await messages('issue_comment', { action: 'created', issue: issue(3, { state: 'closed' }), comment: { body: 'x', created_at: '2026-01-02T00:00:08Z' }, sender: user('tanaka') }, api);
  assert.deepEqual(after.list.map((m) => m.id), ['issue_comment.created:issue']);
  const other = fakeApi({ issue: { state: 'closed', closed_at: '2026-01-02T00:00:04Z', closed_by: user('sato') } });
  const byOther = await messages('issue_comment', { action: 'created', issue: issue(3, { state: 'closed' }), comment: { body: 'x', created_at: '2026-01-02T00:00:03Z' }, sender: user('tanaka') }, other);
  assert.deepEqual(byOther.list.map((m) => m.id), ['issue_comment.created:issue']);
});

test('コメントと閉じるのが離れていたら、別々の行のまま', async () => {
  const is = issue(3, { state: 'closed', closed_at: '2026-01-02T00:10:00Z' });
  const comments = [{ user: user('tanaka'), body: '直しました', created_at: '2026-01-02T00:00:03Z' }];
  const closed = await messages('issues', { action: 'closed', issue: is, sender: user('tanaka') }, fakeApi({ comments }));
  assert.ok(!closed.list[0].text.includes('直しました'));
  const api = fakeApi({ issue: { state: 'closed', closed_at: '2026-01-02T00:10:00Z' } });
  const c = await messages('issue_comment', { action: 'created', issue: issue(3, { state: 'open' }), comment: { body: 'x', created_at: '2026-01-02T00:00:03Z' }, sender: user('tanaka') }, api);
  assert.deepEqual(c.list.map((m) => m.id), ['issue_comment.created:issue']);
});

test('閉じた知らせを送らない設定なら、コメントの行は残す', async () => {
  const table = new Map(TABLE);
  table.set('issues.closed:completed', { ...TABLE.get('issues.closed:completed'), send: false });
  const api = fakeApi({ issue: { state: 'closed', closed_at: '2026-01-02T00:00:04Z' } });
  const c = await messages('issue_comment', { action: 'created', issue: issue(3, { state: 'open' }), comment: { body: 'x', created_at: '2026-01-02T00:00:03Z' }, sender: user('tanaka') }, api, table);
  assert.deepEqual(c.list.map((m) => m.id), ['issue_comment.created:issue']);
});

test('コメント付きで PR を開き直したときも1行', async () => {
  const pr = issue(12, { state: 'open', updated_at: '2026-01-02T00:00:04Z', pull_request: {}, base: { ref: 'main' } });
  const comments = [{ user: user('tanaka'), body: 'もう一度', created_at: '2026-01-02T00:00:03Z' }];
  const r = await messages('pull_request_target', { action: 'reopened', pull_request: pr, sender: user('tanaka') }, fakeApi({ comments }));
  assert.equal(r.result.team.vars.添え, 'もう一度');
  const api = fakeApi({ issue: { state: 'open', updated_at: '2026-01-02T00:00:04Z', pull_request: {} } });
  const c = await messages('issue_comment', { action: 'created', issue: issue(12, { state: 'closed', pull_request: {} }), comment: { body: 'もう一度', created_at: '2026-01-02T00:00:03Z' }, sender: user('tanaka') }, api);
  assert.equal(c.result.foldInto, 'pull_request.reopened');
});

// ---------------------------------------------------------------- 会話のメンション

test('完了の条件4: 田中さんが担当の Issue に佐藤さんが質問し、田中さんが答えると、佐藤さんに @ が付き、田中さんには付かない', async () => {
  const is = issue(7, { user: user('suzuki'), assignees: [user('tanaka')] });
  const ctx = ctxFor('issue_comment', {});
  const fetchStub = async (url) => ({ ok: true, json: async () => (url.includes('/comments') ? [{ user: user('sato'), body: 'これはどう？' }] : []) });
  const api = N.makeApi(ctx, fetchStub, () => {});
  const { list } = await messages('issue_comment', { action: 'created', issue: is, comment: { body: 'こうするよ' }, sender: user('tanaka') }, api);
  const mine = list.find((m) => m.id === 'mine.comment');
  assert.deepEqual(mine.users.sort(), [id('sato'), id('suzuki')].sort());
  assert.ok(!mine.users.includes(id('tanaka')));
});

test('名前を呼ばれた人には「呼んでるよ」だけ', async () => {
  const api = fakeApi({ participants: async () => ['tanaka', 'sato', 'suzuki'] });
  const { list } = await messages('issue_comment', { action: 'created', issue: issue(7), comment: { body: '@sato 見て' }, sender: user('tanaka') }, api);
  const called = list.find((m) => m.id === 'mine.mentioned');
  const comment = list.find((m) => m.id === 'mine.comment');
  assert.deepEqual(called.users, [id('sato')]);
  assert.deepEqual(comment.users, [id('suzuki')]);
});

test('表に無い人には @ を付けない。1つの会話で20人まで', async () => {
  const many = Array.from({ length: 30 }, (_, i) => `p${i}`);
  const byLogin = new Map(many.map((l, i) => [l, { login: l, name: l, id: String(200000000000000000 + i) }]));
  const ctx = { ...ctxFor('issue_comment', { action: 'created', issue: issue(1), comment: { body: 'x' }, sender: user('nobody') }), member: (l) => byLogin.get(l) };
  const r = await N.analyze(ctx, fakeApi({ participants: async () => [...many, 'stranger'] }));
  const list = N.buildMessages(r, TABLE, ctx);
  assert.equal(list.find((m) => m.id === 'mine.comment').users.length, 20);
});

// ---------------------------------------------------------------- 安全

test('件名や本文の @everyone・@here・<@番号> は鳴らない', async () => {
  const is = issue(3, { title: '@everyone <@100000000000000002> 見て' });
  const { list } = await messages('issue_comment', { action: 'created', issue: is, comment: { body: '@here\nよろしく' }, sender: user('tanaka') }, fakeApi({ participants: async () => [] }));
  const text = list.map((m) => m.text).join('\n');
  assert.ok(!/@everyone|@here|<@100000000000000002>/.test(text));
  assert.ok(!text.includes('\n'));
});

test('長い本文は1行に収めて切る', () => {
  const s = N.clean('あ'.repeat(200), 80);
  assert.equal(Array.from(s).length, 81);
});

// ---------------------------------------------------------------- 自動処理の結果

test('通知の自動処理自身の結果は知らせない。失敗は本人にも @', async () => {
  assert.ok((await messages('workflow_run', { action: 'completed', workflow_run: { name: 'GitCaster', conclusion: 'failure' }, sender: user('tanaka') })).skip);
  const { list } = await messages('workflow_run', { action: 'completed', workflow_run: { name: 'Windows ビルド', conclusion: 'failure', head_branch: 'develop', triggering_actor: user('tanaka') }, sender: user('tanaka') });
  assert.deepEqual(list.map((m) => m.id), ['workflow_run.completed:failure', 'mine.run_failed']);
  assert.equal(list[1].text, `<@${id('tanaka')}> ❌ Windows ビルドが失敗しちゃった…（develop）`);
});

// ---------------------------------------------------------------- 送る

test('送る: 混んでいたらやり直す。URL の間違いはすぐ失敗', async () => {
  const seq = [500, 429, 204];
  const f = async () => { const s = seq.shift(); return { ok: s < 300, status: s, json: async () => ({ retry_after: 0.01 }) }; };
  const waits = [];
  assert.deepEqual(await N.post('u', { text: 'x', users: [] }, f, () => {}, async (ms) => waits.push(ms)), { ok: true, status: 204 });
  assert.equal(waits.length, 2);
  const notFound = async () => ({ ok: false, status: 404 });
  assert.equal((await N.post('u', { text: 'x', users: [] }, notFound, () => {}, async () => {})).ok, false);
  let calls = 0;
  const down = async () => { calls++; return { ok: false, status: 503 }; };
  assert.equal((await N.post('u', { text: 'x', users: [] }, down, () => {}, async () => {})).ok, false);
  assert.equal(calls, 4);
});

test('送る: @ は表の相手だけ鳴らし、リンクの見本を出さない', async () => {
  let sent;
  const f = async (url, opt) => { sent = JSON.parse(opt.body); return { ok: true, status: 204 }; };
  await N.post('u', { text: 'x', users: ['1'] }, f, () => {}, async () => {});
  assert.deepEqual(sent.allowed_mentions, { parse: [], users: ['1'] });
  assert.equal(sent.flags, 4);
});

// ---------------------------------------------------------------- 本体

function runWith(env, payload, fetchImpl) {
  const logs = [];
  const files = { '/event.json': JSON.stringify(payload), '/events.csv': TABLE_TEXT };
  return N.run({ GITHUB_EVENT_NAME: 'issues', GITHUB_EVENT_PATH: '/event.json', GITHUB_REPOSITORY: 'owner/game', GITHUB_API_URL: 'https://api.example', ...env }, {
    log: (s) => logs.push(s), fetch: fetchImpl, readFile: (f) => files[f], tablePath: '/events.csv', wait: async () => {},
  }).then((code) => ({ code, logs }));
}

const openedIssue = { action: 'opened', issue: issue(5), sender: user('tanaka') };

test('完了の条件8: 失敗したときもログに URL も Discord の番号も出ない', async () => {
  const { code, logs } = await runWith({ GITCASTER_URLS: URLS_TEXT, GITCASTER_MEMBERS: MEMBERS_TEXT }, openedIssue, async () => ({ ok: false, status: 404 }));
  assert.equal(code, 1);
  const shown = logs.filter((l) => !l.startsWith('::add-mask::')).join('\n');
  assert.ok(!shown.includes('discord.example') && !shown.includes('secret-'));
  for (const [, , i] of MEMBERS) assert.ok(!shown.includes(i));
});

test('送り先の設定し忘れは失敗、フォークの PR は何もせず成功', async () => {
  assert.equal((await runWith({}, openedIssue, async () => ({ ok: true }))).code, 1);
  const fork = { action: 'opened', pull_request: { ...issue(9), head: { repo: { full_name: 'x/game' } }, base: { repo: { full_name: 'owner/game' } } }, sender: user('x') };
  assert.equal((await runWith({ GITHUB_EVENT_NAME: 'pull_request_review' }, fork, async () => ({ ok: true }))).code, 0);
});

test('秘密の値の欄に名前を貼ったなど、形が違うときは貼り直しを案内する（中身はログに出さない）', async () => {
  const urls = await runWith({ GITCASTER_URLS: 'GITCASTER_URLS' }, openedIssue, async () => ({ ok: true }));
  assert.equal(urls.code, 1);
  assert.ok(urls.logs.some((l) => l.includes('中身の形が違います')));
  assert.ok(!urls.logs.some((l) => l.includes('GITCASTER_URLS ') && l.includes('::add-mask')));
  const members = await runWith({ GITCASTER_URLS: URLS_TEXT, GITCASTER_MEMBERS: 'GITCASTER_MEMBERS' }, openedIssue, async () => ({ ok: true }));
  assert.ok(members.logs.some((l) => l.startsWith('::warning::GITCASTER_MEMBERS')));
});

test('送る行を選んで、決めたチャンネルへ送る', async () => {
  const sent = [];
  const { code } = await runWith({ GITCASTER_URLS: URLS_TEXT, GITCASTER_MEMBERS: MEMBERS_TEXT }, openedIssue, async (url, opt) => { if (opt && opt.method === 'POST') sent.push(url); return { ok: true, status: 204, json: async () => [] }; });
  assert.equal(code, 0);
  assert.deepEqual(sent, [URLS.team]);
});

// ---------------------------------------------------------------- すべての行

// 表の「チームの動き」の行を1つずつ起こして、その行が選ばれることを確かめる
function synth(rowId) {
  const [key, cond = ''] = rowId.split(':');
  const [event, action] = key.split('.');
  const p = { sender: user('suzuki') };
  if (action) p.action = action;
  if (action === 'assigned' || action === 'unassigned') p.assignee = user('sato');
  const pr = issue(4, { base: { ref: 'develop' } });
  const conc = (c) => (c === 'other' ? 'neutral' : c);
  switch (event) {
    case 'push':
      Object.assign(p, { ref: 'refs/heads/develop', before: 'a', after: 'b', forced: cond === 'forced', total_commits: cond === 'many' ? 2 : 1, commits: [{ message: 'm' }] });
      break;
    case 'create': case 'delete': Object.assign(p, { ref: 'x', ref_type: cond }); break;
    case 'pull_request':
      p.pull_request = { ...pr, draft: cond === 'draft', merged: cond === 'merged' };
      if (action === 'edited') p.changes = { [cond === 'base' ? 'base' : cond]: {} };
      if (action === 'review_requested') { if (cond === 'team') p.requested_team = { name: 't' }; else p.requested_reviewer = user('sato'); }
      break;
    case 'pull_request_review': p.pull_request = pr; p.review = { state: cond || 'commented' }; break;
    case 'pull_request_review_comment': p.pull_request = pr; p.comment = { body: 'b', in_reply_to_id: 1 }; break;
    case 'pull_request_review_thread': p.pull_request = pr; break;
    case 'issues':
      p.issue = issue(4, { state_reason: cond });
      if (action === 'edited') p.changes = { [cond]: {} };
      break;
    case 'issue_comment': p.issue = issue(4, cond === 'pr' ? { pull_request: {} } : {}); p.comment = { body: 'b' }; break;
    case 'workflow_run': p.workflow_run = { name: 'ビルド', conclusion: conc(cond) }; break;
    case 'check_run': p.check_run = { name: 'c', conclusion: conc(cond) }; break;
    case 'check_suite': p.check_suite = { conclusion: conc(cond) }; break;
    case 'status': p.state = cond; break;
    case 'release': p.release = { name: 'v1', prerelease: cond === 'prerelease' }; break;
    case 'deployment_status': p.deployment_status = { state: cond }; break;
    case 'gollum': p.pages = [{ title: 'p', action: cond }]; break;
    case 'discussion': case 'discussion_comment': p.discussion = issue(4); p.comment = { body: 'b' }; break;
    default: break;
  }
  return { event, payload: p };
}

test('チームの動きの全部の行が、その出来事で選ばれる', async () => {
  const missed = [];
  for (const row of TABLE.values()) {
    if (row.channel !== 'team') continue;
    const { event, payload } = synth(row.id);
    const r = await N.analyze(ctxFor(event, payload), fakeApi());
    if (!r.team || r.team.id !== row.id) missed.push(`${row.id} -> ${r.team ? r.team.id : r.skipReason}`);
  }
  assert.deepEqual(missed, []);
});
