using System;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine.Networking;

namespace KenChanTools.GitCaster
{
    /// <summary>「試しに送る」。その場で Discord に1行送り、届いたかを返す。</summary>
    public static class DiscordTester
    {
        static readonly Regex WebhookUrl = new Regex("^https://(?:(?:canary|ptb)\\.)?discord(?:app)?\\.com/api/webhooks/\\d+/[A-Za-z0-9_-]+/?$");

        public static bool LooksLikeWebhook(string url) => !string.IsNullOrEmpty(url) && WebhookUrl.IsMatch(url.Trim());

        public static void Send(string url, string channelName, Action<bool, string> done)
        {
            if (!LooksLikeWebhook(url)) { done(false, "URL の形が違います"); return; }
            var body = "{\"content\":\"GitCaster の試しの知らせです（" + channelName + "）\",\"allowed_mentions\":{\"parse\":[]},\"flags\":4}";
            var req = new UnityWebRequest(url.Trim(), "POST")
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body)),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = 15,
            };
            req.SetRequestHeader("Content-Type", "application/json");
            var op = req.SendWebRequest();
            op.completed += _ =>
            {
                var code = req.responseCode;
                bool ok = req.result == UnityWebRequest.Result.Success && code >= 200 && code < 300;
                string message = ok ? "届きました"
                    : code == 404 || code == 401 ? "送り先が見つかりません。URL を確かめてください"
                    : code == 429 ? "混んでいます。少し待ってから押してください"
                    : code == 0 ? "つながりません。ネットを確かめてください"
                    : $"送れませんでした（{code}）";
                req.Dispose();
                done(ok, message);
            };
        }
    }
}
