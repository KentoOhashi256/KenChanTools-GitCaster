# Gitea で通知を動かす受け口を建てる

GitHub では GitHub の機械が動かすので、この手順は要りません。Gitea では、自動処理を動かす機械（受け口・act_runner）を自分で用意します。

ビルドやチェックの受け口がもうあっても、**通知だけの受け口を別に1つ足す**のを勧めます。長いビルドの間も、通知が待たされずに届くためです。通知の仕事は数秒で終わり、Unity も要りません。

## 1. 機械を用意する

Mac・Windows・Linux のどれでも動きます。次の物を入れておきます。

- Node.js（送るプログラムと `actions/checkout` が使います）
- git

Gitea のリポジトリ（または組織）の「設定 → Actions」が有効になっていることも確かめます。

## 2. 受け口（act_runner）を建てる

1. Gitea の公式から act_runner を入れる
2. 設定のファイルを作る: `act_runner generate-config > config.yaml`
3. `config.yaml` の次の所を直す
   ```yaml
   runner:
     capacity: 2                 # 出来事が続けて起きても待たないように
     timeout: 10m
     labels:
       - "gitcaster:host"        # この名前で、自動処理のファイルがこの機械を選ぶ
   cache:
     enabled: false              # 通知では使わない
   ```
4. Gitea のリポジトリ（または組織）の「設定 → Actions → Runners → 新しい Runner を作る」で、登録用の鍵をもらう
5. 登録する（鍵は人が打つ。どこにも書き残さない）
   ```sh
   act_runner register --no-interactive --config config.yaml --instance <Gitea のアドレス> --token <登録用の鍵> --name <この機械の名前>
   ```
6. 動かす: `act_runner daemon --config config.yaml`。ずっと動かすなら、機械が起きたときに始まるようにする（Mac は launchd、Windows はタスク スケジューラなど）
   - **Mac では、SSH から `nohup` などで起動しない。** macOS の「ローカルネットワーク」の許可が付かず、git が LAN の Gitea に届かなくなる。`~/Library/LaunchAgents/` に plist を置いて、launchd で起動する（例は下）
   ```xml
   <?xml version="1.0" encoding="UTF-8"?>
   <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
   <plist version="1.0">
     <dict>
       <key>Label</key><string>com.kenchantools.gitcaster-runner</string>
       <key>ProgramArguments</key>
       <array><string><act_runner の場所></string><string>daemon</string><string>--config</string><string>config.yaml</string></array>
       <key>WorkingDirectory</key><string><config.yaml のあるフォルダ></string>
       <key>EnvironmentVariables</key>
       <dict><key>PATH</key><string>/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin</string></dict>
       <key>RunAtLoad</key><true/>
       <key>KeepAlive</key><true/>
       <key>StandardOutPath</key><string><ログのファイル></string>
       <key>StandardErrorPath</key><string><ログのファイル></string>
     </dict>
   </plist>
   ```
   始める: `launchctl bootstrap gui/$(id -u) ~/Library/LaunchAgents/com.kenchantools.gitcaster-runner.plist`。止める: `launchctl bootout gui/$(id -u)/com.kenchantools.gitcaster-runner`

## 3. Unity の画面にラベルを入れる

Unity の `KenChanTools > GitCaster` の「動かす機械」に、ラベルの名前（上の例なら `gitcaster`。`:host` は付けない）を入れます。変えたら自動処理のファイルが書き直されるので、コミットして push します。

## うまく動かないとき

- 仕事が始まらず「待っている」のまま: ラベルの名前が、画面の「動かす機械」と `config.yaml` で同じか確かめる。受け口が動いているか、Gitea の「Runners」の一覧で確かめる
- 仕事のログに `Failed to connect to <アドレス> ... after 1 ms` と出て、git がファイルを取れない（Mac）: 受け口を SSH から起動していないか確かめる。上の手順で launchd から起動し直す
- `node: command not found`: 受け口を起動したときの PATH に Node.js が入っていない。plist の `PATH` に Node.js の場所を足す
