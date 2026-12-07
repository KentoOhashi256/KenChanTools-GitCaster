'use strict';
// KenChanTools GitCaster（Discord 通知）
// GitHub・Gitea の自動処理の中で動き、起きた出来事を出来事の表の文面で Discord へ1行ずつ送る。
// Unity の「GitCaster」の画面が、使う側のリポジトリへこのファイルを写す。直接は書き換えない。
//
// 受け取る物（環境変数）
//   GITCASTER_URLS     送り先。1行に1つ「mine=URL」「team=URL」（リポジトリの設定画面の秘密の値）
//   GITCASTER_MEMBERS  メンバー。1行に1人「ユーザー名<TAB>呼び名<TAB>Discord の番号」（同上）
//   GITHUB_TOKEN            前のコメントやレビューを読むため（読むだけ）
//   GITHUB_EVENT_NAME / GITHUB_EVENT_PATH / GITHUB_REPOSITORY / GITHUB_SERVER_URL / GITHUB_API_URL / GITHUB_WORKFLOW
// 引数: 出来事の表（CSV）の場所。省くと、このファイルと同じ所の events.csv

const fs = require('fs');
const path = require('path');

const MAX_MENTIONS = 20;
const BODY_LENGTH = 80;
const TITLE_LENGTH = 60;
const SAME_OPERATION_MS = 30 * 1000;
const WITH_COMMENT_MS = 10 * 1000;

// ---------------------------------------------------------------- 出来事の表

function parseCsv(text) {
  const rows = [];
  let row = [];
  let field = '';
  let quoted = false;
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (quoted) {
      if (c === '"') {
        if (text[i + 1] === '"') { field += '"'; i++; } else { quoted = false; }
      } else {
        field += c;
      }
    } else if (c === '"') {
      quoted = true;
    } else if (c === ',') {
      row.push(field); field = '';
    } else if (c === '\n' || c === '\r') {
      if (c === '\r' && text[i + 1] === '\n') i++;
      row.push(field); field = '';
      if (row.some((f) => f !== '')) rows.push(row);
      row = [];
    } else {
      field += c;
    }
  }
  row.push(field);
  if (row.some((f) => f !== '')) rows.push(row);
  return rows;
}

function loadTable(text) {
  const warnings = [];
  if (text.charCodeAt(0) === 0xfeff) text = text.slice(1);
  if (text.includes('�')) {
    warnings.push('出来事の表の文字の形式が違うようです。Unity の「GitCaster」の画面で直してください');
  }
  const rows = parseCsv(text);
  const header = rows.shift() || [];
  const col = (name) => header.findIndex((h) => h.trim() === name);
  const idCol = col('番号');
  const sendCol = col('送る');
  const channelCol = col('チャンネル');
  const textCol = col('文面');
  if (idCol < 0 || sendCol < 0 || channelCol < 0 || textCol < 0) {
    throw new Error('出来事の表の見出しが足りません（番号・送る・チャンネル・文面）');
  }
  const table = new Map();
  for (const r of rows) {
    const id = (r[idCol] || '').trim();
    if (!id) continue;
    table.set(id, {
      id,
      send: (r[sendCol] || '').trim() === '送る',
      channel: (r[channelCol] || '').trim() === '自分の番' ? 'mine' : 'team',
      text: r[textCol] || '',
    });
  }
  return { table, warnings };
}

// ---------------------------------------------------------------- 秘密の値

function parseUrls(raw) {
  const urls = {};
  for (const line of String(raw || '').split(/\r?\n/)) {
    const m = line.trim().match(/^(mine|team)\s*=\s*(\S+)$/);
    if (m) urls[m[1]] = m[2];
  }
  return urls;
}

function parseMembers(raw) {
  const members = [];
  for (const line of String(raw || '').split(/\r?\n/)) {
    if (!line.trim()) continue;
    const [login, name, id] = line.split('\t').map((s) => (s || '').trim());
    if (!login) continue;
    members.push({ login, name: name || login, id: /^\d{5,25}$/.test(id || '') ? id : '' });
  }
  return members;
}

function maskSecrets(urls, members, log) {
  for (const u of Object.values(urls)) {
    log(`::add-mask::${u}`);
    const token = u.split('/').pop();
    if (token) log(`::add-mask::${token}`);
  }
  for (const m of members) if (m.id) log(`::add-mask::${m.id}`);
}

// ---------------------------------------------------------------- 文字の安全

// 他の人が書ける文字を1行に収め、@ が鳴らないようにする
function clean(value, max) {
  let s = String(value == null ? '' : value)
    .replace(/[\r\n\t]+/g, ' ')
    .replace(/\s{2,}/g, ' ')
    .trim()
    .replace(/@/g, '@​')
    .replace(/<([@#&!:])/g, '<​$1');
  const chars = Array.from(s);
  if (max && chars.length > max) s = chars.slice(0, max).join('') + '…';
  return s;
}

function firstLine(s) {
  return String(s || '').split(/\r?\n/)[0];
}

function render(template, vars) {
  return template.replace(/\{([^{}]+)\}/g, (_, key) => (key in vars ? vars[key] : ''));
}

// 本文やコメントで名前を呼ばれた人（コードの中は除く）
function mentionsIn(text) {
  const names = [];
  const body = String(text || '').replace(/```[\s\S]*?```/g, ' ').replace(/`[^`]*`/g, ' ');
  const re = /(^|[^A-Za-z0-9_`])@([A-Za-z0-9][A-Za-z0-9._-]*)/g;
  let m;
  while ((m = re.exec(body))) names.push(m[2].replace(/[.]+$/, ''));
  return names;
}

// ---------------------------------------------------------------- 出来事を読む

const CONCLUSIONS = ['success', 'failure', 'cancelled', 'skipped', 'timed_out', 'action_required', 'startup_failure'];
const NO_ACTION_EVENTS = new Set(['push', 'create', 'delete', 'status', 'gollum', 'fork', 'page_build', 'public', 'repository_dispatch']);

function login(user) {
  return user ? user.login || user.username || user.name || '' : '';
}

function lower(s) {
  return String(s || '').toLowerCase();
}

function sameOperation(item) {
  // 作ると同時に付けた担当・レビューの依頼・ラベルは、「作ったよ」に含める
  if (!item || !item.created_at || !item.updated_at) return false;
  return Math.abs(Date.parse(item.updated_at) - Date.parse(item.created_at)) < SAME_OPERATION_MS;
}

// 「コメント付きで閉じる」のように、コメントのすぐ後に閉じた・開き直した
function nearInTime(a, b) {
  if (!a || !b) return false;
  return Math.abs(Date.parse(a) - Date.parse(b)) < WITH_COMMENT_MS;
}

function reviewState(review) {
  const s = lower(review && (review.state || review.type));
  if (s.includes('approve')) return 'approved';
  if (s.includes('change') || s.includes('reject')) return 'changes_requested';
  return 'commented';
}

// 1つの出来事から、送る候補を作る。
// 戻り値: { team: { id, vars } | null, mine: [{ id, vars, to: [ユーザー名] }], skipReason }
async function analyze(ctx, api) {
  const p = ctx.payload;
  let event = ctx.event === 'pull_request_target' ? 'pull_request' : ctx.event;
  let action = p.action || '';
  const actor = login(p.sender) || login(p.pusher);
  const name = (l) => ctx.displayName(l);
  const out = { team: null, mine: [] };
  const team = (id, extra) => { out.team = { id, vars: extra || {} }; };
  const mine = (id, to, extra) => { out.mine.push({ id, to, vars: extra || {} }); };

  const issue = p.pull_request || p.issue || p.discussion || null;
  const vars = {
    人: clean(name(actor)),
    番号: issue && issue.number ? (issue.html_url ? `[#${issue.number}](${issue.html_url})` : `#${issue.number}`) : '',
    件名: clean(issue && issue.title, TITLE_LENGTH),
    本文: clean((p.comment && p.comment.body) || (p.review && (p.review.body || p.review.content)) || '', BODY_LENGTH),
    ラベル: clean(p.label && p.label.name),
    マイルストーン: clean((p.milestone && p.milestone.title) || (issue && issue.milestone && issue.milestone.title)),
  };
  out.vars = vars;

  // Gitea は、コメントだけのレビューを pull_request_review_comment の名前で送ってくる
  if (event === 'pull_request_review_comment' && p.review && !p.comment) {
    event = 'pull_request_review';
    action = 'submitted';
  }

  // Gitea は、ラベルの付け外しを label_updated の名前で送り、付けた・外したラベルは changes に入れる
  if (action === 'label_updated' || action === 'label_cleared') {
    const names = (list) => (list || []).map((l) => l && l.name).filter(Boolean);
    const added = names(p.changes && p.changes.added_labels);
    const removed = names(p.changes && p.changes.removed_labels);
    if (added.length) { action = 'labeled'; vars.ラベル = clean(added.join('」「')); }
    else if (removed.length) { action = 'unlabeled'; vars.ラベル = clean(removed.join('」「')); }
    else return skip(out, '付けた・外したラベルが分からない');
  }

  // Gitea は、担当を付けた・外した相手を送ってこない。付けたときは今の担当の全員にする
  const assigneesOf = (item) => {
    if (p.assignee) return [login(p.assignee)].filter(Boolean);
    if (action !== 'assigned') return [];
    const list = (item.assignees || []).map(login);
    if (item.assignee) list.push(login(item.assignee));
    return [...new Set(list.filter(Boolean))];
  };

  const idOf = (cond) => (NO_ACTION_EVENTS.has(event) || !action ? event : `${event}.${action}`) + (cond ? `:${cond}` : '');

  switch (event) {
    case 'push': {
      const ref = p.ref || '';
      if (ref.startsWith('refs/tags/')) return skip(out, 'タグの push は「タグを付けたよ」だけ');
      const zero = /^0+$/;
      if (p.deleted || zero.test(p.after || '')) return skip(out, 'ブランチを消した push は「消したよ」だけ');
      vars.ブランチ = clean(ref.replace(/^refs\/heads\//, ''));
      if (p.forced) { team(idOf('forced')); break; }
      if (await api.isMergeCommit(p.after, p.head_commit)) return skip(out, 'マージで入ったコミットは「マージされたよ」だけ');
      const commits = p.commits || [];
      const count = p.total_commits || p.size || commits.length;
      if (!count) return skip(out, 'コミットが無い');
      const head = p.head_commit || commits[commits.length - 1] || {};
      vars.件名 = clean(firstLine(head.message), TITLE_LENGTH);
      vars.件数 = String(count);
      team(idOf(count === 1 ? 'one' : 'many'));
      break;
    }
    case 'create':
    case 'delete': {
      const tag = p.ref_type === 'tag';
      vars[tag ? 'タグ' : 'ブランチ'] = clean(p.ref);
      team(idOf(tag ? 'tag' : 'branch'));
      break;
    }
    case 'pull_request': {
      const pr = p.pull_request;
      const author = login(pr.user);
      vars.ブランチ = clean(pr.base && pr.base.ref);
      switch (action) {
        case 'opened':
          team(idOf(pr.draft ? 'draft' : 'normal'));
          await addMentions(out, pr.body, []);
          break;
        case 'closed':
          team(idOf(pr.merged ? 'merged' : 'closed'));
          mine(pr.merged ? 'mine.merged' : 'mine.closed', [author]);
          await attachComment(pr);
          break;
        case 'reopened':
          team(idOf());
          await attachComment(pr);
          break;
        case 'edited': {
          const ch = p.changes || {};
          if (ch.title) team(idOf('title'));
          else if (ch.base) team(idOf('base'));
          else if (ch.body) team(idOf('body'));
          else return skip(out, '変わった所が分からない');
          break;
        }
        case 'review_requested':
        case 'review_request_removed': {
          const who = login(p.requested_reviewer);
          vars.相手 = clean(name(who));
          vars.チーム = clean(p.requested_team && p.requested_team.name);
          const cond = action === 'review_requested' ? (p.requested_team ? 'team' : 'user') : '';
          if (!(action === 'review_requested' && sameOperation(pr))) team(idOf(cond));
          if (action === 'review_requested' && who) mine('mine.review_requested', [who]);
          break;
        }
        case 'assigned':
        case 'unassigned': {
          const who = assigneesOf(pr);
          if (!who.length) return skip(out, '担当を付けた・外した相手が分からない');
          vars.相手 = clean(who.map(name).join('さん・'));
          if (!(action === 'assigned' && sameOperation(pr))) team(idOf());
          if (action === 'assigned') mine('mine.pr_assigned', who);
          break;
        }
        case 'labeled':
        case 'milestoned':
          if (!sameOperation(pr)) team(idOf());
          break;
        case 'unlabeled':
          team(idOf('one'));
          break;
        case 'ready_for_review':
          team(idOf());
          mine('mine.ready_for_review', (pr.requested_reviewers || []).map(login));
          break;
        case 'synchronize': {
          team(idOf());
          const reviews = await api.reviews(pr.number);
          const latest = new Map();
          for (const r of reviews) if (login(r.user)) latest.set(lower(login(r.user)), r);
          const askers = [...latest.values()].filter((r) => reviewState(r) === 'changes_requested').map((r) => login(r.user));
          if (askers.length) mine('mine.fixed_after_changes', askers);
          break;
        }
        default:
          team(idOf());
      }
      break;
    }
    case 'pull_request_review': {
      const pr = p.pull_request;
      const author = login(pr.user);
      if (action === 'submitted') {
        const state = reviewState(p.review);
        team(idOf(state));
        mine(`mine.${state === 'commented' ? 'reviewed' : state}`, [author]);
        await addMentions(out, p.review && (p.review.body || p.review.content), [author]);
      } else {
        team(idOf());
      }
      break;
    }
    case 'pull_request_review_comment': {
      // コードの行へのコメントは、レビューを出した知らせにまとめる。返信だけは会話として扱う
      if (!p.comment || !p.comment.in_reply_to_id) return skip(out, 'コードの行へのコメントはレビューの知らせにまとめる');
      team(idOf());
      if (action === 'created') await conversation(ctx, api, out, p.pull_request, true, p.comment.body);
      break;
    }
    case 'issues': {
      const is = p.issue;
      switch (action) {
        case 'opened':
          team(idOf());
          await addMentions(out, is.body, []);
          break;
        case 'closed': {
          const reason = lower(is.state_reason);
          team(idOf(reason === 'not_planned' ? 'not_planned' : reason === 'duplicate' ? 'duplicate' : 'completed'));
          mine('mine.issue_completed', await api.participants(is, false));
          await attachComment(is);
          break;
        }
        case 'reopened':
          team(idOf());
          mine('mine.issue_reopened', await api.participants(is, false));
          await attachComment(is);
          break;
        case 'edited': {
          const ch = p.changes || {};
          if (ch.title) team(idOf('title'));
          else if (ch.body) team(idOf('body'));
          else return skip(out, '変わった所が分からない');
          break;
        }
        case 'assigned':
        case 'unassigned': {
          const who = assigneesOf(is);
          if (!who.length) return skip(out, '担当を付けた・外した相手が分からない');
          vars.相手 = clean(who.map(name).join('さん・'));
          if (!(action === 'assigned' && sameOperation(is))) team(idOf());
          if (action === 'assigned') mine('mine.issue_assigned', who);
          break;
        }
        case 'labeled':
        case 'milestoned':
          if (!sameOperation(is)) team(idOf());
          break;
        case 'unlabeled':
          team(idOf('one'));
          break;
        case 'transferred':
          vars.移動先 = clean(p.changes && p.changes.new_repository && p.changes.new_repository.full_name);
          team(idOf());
          break;
        case 'typed':
          vars.種類 = clean(is.type && is.type.name);
          team(idOf());
          break;
        default:
          team(idOf());
      }
      break;
    }
    case 'issue_comment': {
      const is = p.issue;
      const isPr = !!is.pull_request;
      if (action === 'pinned') { team(idOf()); break; }
      team(idOf(isPr ? 'pr' : 'issue'));
      if (action === 'created') {
        await conversation(ctx, api, out, is, isPr, p.comment.body);
        out.foldInto = await closedRightAfter(is, p.comment);
      }
      break;
    }
    case 'workflow_run': {
      const run = p.workflow_run || {};
      const runName = run.name || (p.workflow && p.workflow.name) || run.display_title || '';
      if (ctx.workflow && runName === ctx.workflow) return skip(out, '通知の自動処理自身の結果は知らせない');
      vars.処理 = clean(runName);
      vars.ブランチ = clean(run.head_branch);
      if (action !== 'completed') { team(idOf()); break; }
      const conclusion = lower(run.conclusion);
      vars.結果 = clean(conclusion);
      team(idOf(CONCLUSIONS.includes(conclusion) ? conclusion : 'other'));
      const who = login(run.triggering_actor) || login(run.actor) || actor;
      // 自動処理の結果だけは、本人にも送る
      if (conclusion === 'failure' || conclusion === 'startup_failure' || conclusion === 'timed_out') mine('mine.run_failed', [who], { self: true });
      if (conclusion === 'success') mine('mine.run_succeeded', [who], { self: true });
      break;
    }
    case 'check_run':
    case 'check_suite': {
      const c = p.check_run || p.check_suite || {};
      vars.チェック = clean(c.name || (c.app && c.app.name));
      vars.ブランチ = clean(c.head_branch || (c.check_suite && c.check_suite.head_branch));
      vars.結果 = clean(c.conclusion);
      if (action === 'completed') {
        const cc = lower(c.conclusion);
        team(idOf(cc === 'success' ? 'success' : cc === 'failure' ? 'failure' : 'other'));
      } else {
        team(idOf());
      }
      break;
    }
    case 'status': {
      vars.チェック = clean(p.context);
      vars.コミット = clean(String(p.sha || '').slice(0, 7));
      const st = lower(p.state);
      team(idOf(['success', 'failure', 'error', 'pending'].includes(st) ? st : 'pending'));
      break;
    }
    case 'release': {
      const r = p.release || {};
      vars.名前 = clean(r.name || r.tag_name);
      vars.タグ = clean(r.tag_name);
      team(idOf(action === 'published' ? (r.prerelease ? 'prerelease' : 'release') : ''));
      break;
    }
    case 'registry_package':
    case 'package': {
      const pk = p.registry_package || p.package || {};
      vars.名前 = clean(pk.name);
      event = 'registry_package';
      team(idOf());
      break;
    }
    case 'deployment':
    case 'deployment_status': {
      const d = p.deployment || {};
      vars.環境 = clean(d.environment);
      vars.ブランチ = clean(d.ref);
      if (event === 'deployment_status') {
        const st = lower(p.deployment_status && p.deployment_status.state);
        vars.状態 = clean(st);
        const cond = st === 'success' ? 'success' : st === 'failure' || st === 'error' ? 'failure' : st === 'inactive' ? 'inactive' : 'in_progress';
        team(idOf(cond));
      } else {
        team(idOf());
      }
      break;
    }
    case 'page_build':
      vars.結果 = clean(p.build && p.build.status);
      team(idOf());
      break;
    case 'milestone':
      vars.名前 = clean(p.milestone && p.milestone.title);
      team(idOf());
      break;
    case 'label':
      vars.名前 = clean(p.label && p.label.name);
      team(idOf());
      break;
    case 'gollum': {
      const page = (p.pages && p.pages[0]) || p;
      vars.名前 = clean(page.title || page.page_name);
      const a = lower(page.action || p.action);
      team(idOf(a.startsWith('delete') ? 'deleted' : a.startsWith('edit') ? 'edited' : 'created'));
      break;
    }
    case 'discussion':
      if (action === 'transferred') vars.移動先 = clean(p.changes && p.changes.new_repository && p.changes.new_repository.full_name);
      team(idOf());
      break;
    case 'discussion_comment':
      team(idOf());
      break;
    case 'fork':
      vars.名前 = clean(p.forkee && p.forkee.full_name);
      team(idOf());
      break;
    case 'repository_dispatch':
      vars.合図 = clean(p.action || p.event_type);
      team(idOf());
      break;
    case 'branch_protection_rule':
      vars.ブランチ = clean(p.rule && p.rule.name);
      team(idOf());
      break;
    case 'merge_group':
      vars.ブランチ = clean(p.merge_group && p.merge_group.base_ref && p.merge_group.base_ref.replace(/^refs\/heads\//, ''));
      team(idOf());
      break;
    default:
      team(idOf());
  }
  return out;

  // 閉じた・開き直した知らせに、同じ人がその直前に書いたコメントを付ける
  async function attachComment(item) {
    const at = item.state === 'open' ? item.updated_at : item.closed_at || item.updated_at;
    if (!out.team || !at) return;
    const list = await api.comments(item.number);
    const c = [...list].reverse().find((x) => lower(login(x.user)) === lower(actor) && nearInTime(x.created_at, at)
      && Date.parse(x.created_at) <= Date.parse(at) + 1000);
    if (c && c.body) out.team.vars.添え = clean(c.body, BODY_LENGTH);
  }

  // コメントのすぐ後に同じ操作で閉じた・開き直したなら、その知らせの番号を返す（コメントの行はそちらにまとめる）
  async function closedRightAfter(item, comment) {
    if (!api.issue) return '';
    const now = await api.issue(item.number);
    if (!now || !now.state) return '';
    // 出来事の中身は閉じた後に作られることがあるので、閉じたかどうかは今の状態と閉じた時刻で見る
    if (now.state === 'open') {
      // 開き直した時刻は分からないので、出来事の中身ではまだ閉じていたときだけ
      if (item.state !== 'closed' || !nearInTime(now.updated_at, comment.created_at)) return '';
      return item.pull_request ? 'pull_request.reopened' : 'issues.reopened';
    }
    // 閉じた後に書かれたコメントや、閉じた人と違う人のコメントはまとめない（「閉じたよ」の行には付かないため）
    if (!nearInTime(now.closed_at, comment.created_at)) return '';
    if (Date.parse(comment.created_at) > Date.parse(now.closed_at) + 1000) return '';
    if (now.closed_by && login(now.closed_by) && lower(login(now.closed_by)) !== lower(actor)) return '';
    if (item.pull_request) {
      const merged = now.pull_request && (now.pull_request.merged_at || now.pull_request.merged);
      return `pull_request.closed:${merged ? 'merged' : 'closed'}`;
    }
    const reason = lower(now.state_reason);
    return `issues.closed:${reason === 'not_planned' ? 'not_planned' : reason === 'duplicate' ? 'duplicate' : 'completed'}`;
  }

  async function conversation(c, a, o, item, isPr, body) {
    const named = await addMentions(o, body, []);
    const people = (await a.participants(item, isPr)).filter((l) => !named.has(lower(l)));
    mine('mine.comment', people);
  }

  async function addMentions(o, body, already) {
    const named = new Set(mentionsIn(body).map(lower));
    for (const l of already) named.delete(lower(l));
    if (named.size) mine('mine.mentioned', [...named]);
    return named;
  }
}

function skip(out, reason) {
  out.team = null;
  out.mine = [];
  out.skipReason = reason;
  return out;
}

// ---------------------------------------------------------------- 送る文を組み立てる

// 重ならない決まり: 同じ人には1つの操作で1回だけ @ を付ける。操作した本人には付けない（自動処理の結果だけは付ける）
function buildMessages(result, table, ctx) {
  const messages = [];
  const actor = lower(login(ctx.payload.sender) || login(ctx.payload.pusher));
  // 閉じた・開き直した知らせが送られるなら、コメントの行はそちらにまとめる
  const folded = result.foldInto && table.get(result.foldInto) && table.get(result.foldInto).send;
  if (result.team && !folded) {
    const row = table.get(result.team.id);
    if (row && row.send) {
      const vars = { ...result.vars, ...result.team.vars };
      const extra = vars.添え ? `\n> ${vars.添え}` : '';
      messages.push({ id: row.id, channel: row.channel, text: render(row.text, vars) + extra, users: [] });
    }
  }
  const done = new Set();
  // 名前を呼ばれた人を先にする（「呼んでるよ」だけを送るため）
  const order = [...result.mine].sort((a, b) => (a.id === 'mine.mentioned' ? -1 : b.id === 'mine.mentioned' ? 1 : 0));
  let budget = MAX_MENTIONS;
  for (const m of order) {
    const row = table.get(m.id);
    const users = [];
    for (const l of m.to) {
      const key = lower(l);
      if (!key || done.has(key)) continue;
      if (key === actor && !m.vars.self) continue;
      const member = ctx.member(l);
      if (!member || !member.id) continue;
      done.add(key);
      if (budget <= 0) break;
      budget--;
      users.push(member.id);
    }
    if (!row || !row.send || !users.length) continue;
    const vars = { ...result.vars, ...m.vars };
    delete vars.self;
    const prefix = row.channel === 'mine' ? users.map((id) => `<@${id}>`).join(' ') + ' ' : '';
    messages.push({ id: row.id, channel: row.channel, text: prefix + render(row.text, vars), users: row.channel === 'mine' ? users : [] });
  }
  for (const msg of messages) {
    const chars = Array.from(msg.text);
    if (chars.length > 1900) msg.text = chars.slice(0, 1900).join('') + '…';
  }
  return messages;
}

// ---------------------------------------------------------------- 読み出し（GitHub・Gitea の API）

function makeApi(ctx, fetchImpl, log) {
  const base = (ctx.api || '').replace(/\/$/, '');
  // quiet: 無いことがふつうの読み出し（GitHub と Gitea で場所が違う物を両方試すとき）は、404 をログに出さない
  async function get(p, quiet) {
    if (!base || !ctx.token) return null;
    try {
      const res = await fetchImpl(base + p, {
        headers: { Authorization: `token ${ctx.token}`, Accept: 'application/json', 'User-Agent': 'kenchantools-gitcaster' },
      });
      if (!res.ok) { if (!(quiet && res.status === 404)) log(`読み出しに失敗しました（HTTP ${res.status}）`); return null; }
      return await res.json();
    } catch (e) {
      log(`読み出しに失敗しました（${e.name}）`);
      return null;
    }
  }
  const repo = ctx.repo;
  return {
    async reviews(number) {
      return (await get(`/repos/${repo}/pulls/${number}/reviews?per_page=100&limit=100`)) || [];
    },
    async issue(number) {
      return get(`/repos/${repo}/issues/${number}`);
    },
    async comments(number) {
      const all = [];
      for (let page = 1; page <= 3; page++) {
        const list = await get(`/repos/${repo}/issues/${number}/comments?per_page=100&limit=100&page=${page}`);
        if (!Array.isArray(list) || !list.length) break;
        all.push(...list);
        if (list.length < 100) break;
      }
      return all;
    },
    // 会話に入っている人: 作った人、担当、前にコメントした人、本文やコメントで名前を呼ばれた人
    async participants(item, isPr) {
      const set = [];
      const add = (l) => { if (l) set.push(l); };
      add(login(item.user));
      for (const a of item.assignees || []) add(login(a));
      if (item.assignee) add(login(item.assignee));
      mentionsIn(item.body).forEach(add);
      for (const c of await this.comments(item.number)) { add(login(c.user)); mentionsIn(c.body).forEach(add); }
      if (isPr) for (const r of await this.reviews(item.number)) { add(login(r.user)); mentionsIn(r.body).forEach(add); }
      const seen = new Set();
      return set.filter((l) => !seen.has(lower(l)) && seen.add(lower(l)));
    },
    async isMergeCommit(sha, headCommit) {
      if (!sha) return false;
      const gh = await get(`/repos/${repo}/commits/${sha}/pulls`, true);
      if (Array.isArray(gh)) return gh.some((pr) => pr.merged_at && pr.merge_commit_sha === sha);
      const gt = await get(`/repos/${repo}/commits/${sha}/pull`, true);
      if (gt && gt.number) return !!gt.merged && gt.merge_commit_sha === sha;
      return /^Merge pull request /.test(firstLine(headCommit && headCommit.message));
    },
  };
}

// ---------------------------------------------------------------- Discord へ送る

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function post(url, msg, fetchImpl, log, wait = sleep) {
  const body = JSON.stringify({
    content: msg.text,
    allowed_mentions: { parse: [], users: msg.users.slice(0, 100) },
    flags: 4, // リンクの見本を出さない
  });
  const delays = [2000, 5000, 10000];
  for (let attempt = 0; ; attempt++) {
    let status = 0;
    let retryAfter = 0;
    try {
      const res = await fetchImpl(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body });
      status = res.status;
      if (res.ok) return { ok: true, status };
      if (status === 429) {
        const data = await res.json().catch(() => ({}));
        retryAfter = Math.min(30, Number(data.retry_after) || 1) * 1000;
      }
    } catch (e) {
      status = 0;
    }
    const retryable = status === 0 || status === 429 || status >= 500;
    if (!retryable || attempt >= delays.length) return { ok: false, status };
    log(`Discord が受け取らなかったので、やり直します（${status ? 'HTTP ' + status : 'つながらない'}）`);
    await wait(retryAfter || delays[attempt]);
  }
}

// ---------------------------------------------------------------- 本体

function isUntrustedRun(ctx) {
  const p = ctx.payload;
  const pr = p.pull_request;
  if (pr && pr.head && pr.head.repo && pr.base && pr.base.repo && pr.head.repo.full_name !== pr.base.repo.full_name) return true;
  return /\[bot\]$/.test(login(p.sender)) && login(p.sender).startsWith('dependabot');
}

async function run(env, deps) {
  const log = deps.log;
  const fetchImpl = deps.fetch;
  const payload = JSON.parse(deps.readFile(env.GITHUB_EVENT_PATH));
  const urls = parseUrls(env.GITCASTER_URLS);
  const members = parseMembers(env.GITCASTER_MEMBERS);
  maskSecrets(urls, members, log);
  const byLogin = new Map(members.map((m) => [lower(m.login), m]));
  const ctx = {
    event: env.GITHUB_EVENT_NAME,
    payload,
    repo: env.GITHUB_REPOSITORY,
    api: env.GITHUB_API_URL || (env.GITHUB_SERVER_URL ? env.GITHUB_SERVER_URL.replace(/\/$/, '') + '/api/v1' : ''),
    token: env.GITHUB_TOKEN,
    workflow: env.GITHUB_WORKFLOW,
    member: (l) => byLogin.get(lower(l)),
    displayName: (l) => (byLogin.get(lower(l)) || {}).name || l || '',
  };

  if (!urls.mine && !urls.team) {
    if (isUntrustedRun(ctx)) { log('送り先が渡されない実行なので、送りません'); return 0; }
    if (String(env.GITCASTER_URLS || '').trim()) {
      // 名前を値の欄に貼ってしまったときなど。中身はログに出さない
      log('::error::GITCASTER_URLS の中身の形が違います。Unity の「GitCaster」の画面で「値をもう一度コピー」を押し、値の欄に貼り直してください');
    } else {
      log('::error::Discord の送り先が設定されていません。Unity の「GitCaster」の画面で設定してください');
    }
    return 1;
  }
  if (String(env.GITCASTER_MEMBERS || '').trim() && !members.some((m) => m.id)) {
    log('::warning::GITCASTER_MEMBERS の中身の形が違うので、@ を付けられません。Unity の「GitCaster」の画面でメンバーを貼り直してください');
  }

  const { table, warnings } = loadTable(deps.readFile(deps.tablePath));
  warnings.forEach((w) => log(`::warning::${w}`));

  const result = await analyze(ctx, makeApi(ctx, fetchImpl, log));
  if (result.skipReason) { log(`送りません: ${result.skipReason}`); return 0; }
  const messages = buildMessages(result, table, ctx);
  if (!messages.length) { log('送る行はありません'); return 0; }

  let failed = 0;
  for (const msg of messages) {
    const url = urls[msg.channel];
    if (!url) { log(`::warning::${msg.channel === 'mine' ? '自分の番' : 'チームの動き'}の送り先がありません`); continue; }
    const r = await post(url, msg, fetchImpl, log, deps.wait);
    if (r.ok) log(`送りました: ${msg.id}`);
    else { failed++; log(`::error::Discord に送れませんでした（${msg.id}、${r.status ? 'HTTP ' + r.status : 'つながらない'}）。送り先の URL を確かめてください`); }
  }
  return failed ? 1 : 0;
}

module.exports = { parseCsv, loadTable, parseUrls, parseMembers, clean, render, mentionsIn, analyze, buildMessages, makeApi, post, run };

if (require.main === module) {
  const tablePath = process.argv[2] || path.join(__dirname, 'events.csv');
  run(process.env, {
    log: (s) => console.log(s),
    fetch: globalThis.fetch,
    readFile: (f) => fs.readFileSync(f, 'utf8'),
    tablePath,
  }).then((code) => { process.exitCode = code; }, (e) => {
    console.log(`::error::通知の処理で問題が起きました: ${e.message}`);
    process.exitCode = 1;
  });
}
