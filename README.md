# [C#] Cloudflare 免費中文語音合成沒了: MeloTTS 下架後 Aura 念中文的實測結果

![cover](assets/cover.png)

Workers AI 原本有支援中文的 TTS 模型 `@cf/myshell-ai/melotts`，2026-11-20 下架後，目錄裡的 TTS 只剩 Deepgram Aura 系列（aura-1、aura-2-en 英文，aura-2-es 西班牙文）。官方建議的替代是 aura-2-en。我想確認兩件事：下架是真的回錯誤，還是文件先行；以及把繁體中文直接餵給英文 Aura 模型，會報錯、跳過中文，還是硬念。判斷念得對不對的方法是把產出的 WAV 再送回 `@cf/openai/whisper-large-v3-turbo` 轉錄，看它聽到了什麼。

實測使用既有測試帳號的正式 API，範例文字為自創，憑證只從環境變數讀取。

## 結果

MeloTTS 確定沒了，呼叫直接回 HTTP 410、錯誤碼 5028，訊息寫明 deprecated 日期。Aura-2 餵中文不報錯也不跳過，而是逐字用接近拼音的發音慢慢念：19 個字元產出 8.80 秒音訊，每字元 0.463 秒，是英文（0.070 秒/字元）的 6.6 倍；Whisper 回轉錄聽到的是 "Mihau,Zhi,Xi,Yi,Zi,Taibei,Dijongwen,Yuyen,Hicheng,Xi,Xi"，音節大致對得上原文，但聲調與連讀都不存在，聽感是外國人逐字念拼音。Aura-1 便宜一半、速度正常（0.173 秒/字元），但內容直接念錯，Whisper 聽到的是與原文無關的句子還重複兩次。兩個都不構成可用的中文 TTS，差別只在錯法：Aura-2 是慢而可辨識，Aura-1 是快而不可信。

成本方面，Aura 的 Neurons 計費與字元數精確成正比，回應 header `cf-ai-neurons` 與官方費率乘字元數完全吻合（51 字元 139.09、19 字元 51.82 / 25.91），沒有固定開銷。官方價格：Workers AI 每日免費 10,000 Neurons、00:00 UTC 重置，超額 US$0.011/1,000 Neurons；aura-2-en US$0.030/千字元（2,727.27 Neurons）、aura-1 US$0.015/千字元（1,363.64 Neurons），已下架的 MeloTTS 原價 US$0.0002/音訊分鐘（18.63 Neurons）。換算下來免費額度一天約可合成 Aura-2 英文 3,666 字元或 Aura-1 7,333 字元；MeloTTS 還在時同樣額度約是 536 分鐘音訊。中文長文用 Aura 硬念，除了品質不行，逐字元計費也讓它比舊方案貴一個數量級以上。

## 程式碼

環境：.NET SDK 11.0.101，TargetFramework net11.0，專案在 `src/ChineseTtsLab`，產出的 WAV 寫到執行目錄的 `out/`。

```csharp
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

// Cloudflare Workers AI used to have a Chinese TTS model (@cf/myshell-ai/melotts).
// It was deprecated on 2026-11-20 and the catalog now lists only Deepgram Aura
// models (English / Spanish). This program checks three things against the
// live API: the deprecated model really is gone, what the English Aura models
// do when fed Traditional Chinese text, and what each request costs in Neurons
// (returned in the cf-ai-neurons response header).
// To judge the Chinese output without listening, the generated WAV is sent
// back through whisper-large-v3-turbo and the transcript is printed.
// Credentials come from environment variables; nothing real is hard-coded.

string accountId = Environment.GetEnvironmentVariable("ACCOUNT_ID") ?? "";
string token = Environment.GetEnvironmentVariable("CLOUDFLARE_API_TOKEN") ?? "";
if (accountId.Length == 0 || token.Length == 0)
{
    Console.WriteLine("FAIL env ACCOUNT_ID / CLOUDFLARE_API_TOKEN not set");
    return 1;
}

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
string baseUrl = $"https://api.cloudflare.com/client/v4/accounts/{accountId}/ai/run";

int pass = 0, fail = 0;
void Check(bool ok, string name, string detail)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name} {detail}");
    if (ok) pass++; else fail++;
}

async Task<(int Http, byte[] Body, string? Neurons, long Ms)> CallAsync(string model, object payload)
{
    var sw = Stopwatch.StartNew();
    using var content = new StringContent(
        JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
    using var resp = await http.PostAsync($"{baseUrl}/{model}", content);
    byte[] body = await resp.Content.ReadAsByteArrayAsync();
    sw.Stop();
    string? neurons = resp.Headers.TryGetValues("cf-ai-neurons", out var v)
        ? string.Join(",", v) : null;
    return ((int)resp.StatusCode, body, neurons, sw.ElapsedMilliseconds);
}

// WAV from Aura is 24 kHz 16-bit mono linear PCM; the data-chunk size in the
// header is a streaming placeholder, so duration comes from the byte count.
double WavSeconds(byte[] wav) => (wav.Length - 44) / (24000.0 * 2);
bool IsWav(byte[] b) => b.Length > 44
    && Encoding.ASCII.GetString(b, 0, 4) == "RIFF"
    && Encoding.ASCII.GetString(b, 8, 4) == "WAVE";

async Task<string> TranscribeAsync(byte[] wav, string language)
{
    var (httpStatus, body, neurons, ms) = await CallAsync(
        "@cf/openai/whisper-large-v3-turbo",
        new { audio = Convert.ToBase64String(wav), language, task = "transcribe" });
    if (httpStatus != 200) return $"<whisper http={httpStatus}>";
    using var doc = JsonDocument.Parse(body);
    string text = doc.RootElement.GetProperty("result").GetProperty("text").GetString() ?? "";
    Console.WriteLine($"  whisper neurons={neurons} elapsed_ms={ms} transcript=\"{text.Trim()}\"");
    return text.Trim();
}

Directory.CreateDirectory("out");

// 1. The old Chinese model: documented as deprecated 2026-11-20.
var melo = await CallAsync("@cf/myshell-ai/melotts",
    new { prompt = "你好，這是中文語音合成測試。", lang = "zh" });
string meloBody = Encoding.UTF8.GetString(melo.Body);
Console.WriteLine($"melotts-zh http={melo.Http} elapsed_ms={melo.Ms} body={meloBody}");
Check(melo.Http == 410 && meloBody.Contains("\"code\":5028"),
    "melotts-deprecated", $"http={melo.Http} code5028={meloBody.Contains("\"code\":5028")}");

// 2. Aura-2 English baseline, then the same model fed Traditional Chinese.
string enText = "Hello, this is a speech synthesis test from Taipei.";
string zhText = "你好，這是來自台北的中文語音合成測試。";

async Task<(byte[] Wav, double Neurons, double Seconds)> AuraAsync(
    string name, string model, string text, double neuronsPer1KChars)
{
    var r = await CallAsync(model, new
    {
        text,
        encoding = "linear16",
        container = "wav",
        sample_rate = 24000,
    });
    double neurons = double.TryParse(r.Neurons, out var n) ? n : -1;
    double seconds = IsWav(r.Body) ? WavSeconds(r.Body) : 0;
    Console.WriteLine(
        $"{name} model={model} chars={text.Length} http={r.Http} bytes={r.Body.Length} " +
        $"seconds={seconds:F2} sec_per_char={seconds / text.Length:F3} " +
        $"neurons={neurons:F2} elapsed_ms={r.Ms}");
    if (IsWav(r.Body)) await File.WriteAllBytesAsync($"out/{name}.wav", r.Body);
    double expected = text.Length * neuronsPer1KChars / 1000.0;
    Check(r.Http == 200 && IsWav(r.Body), $"{name}-audio",
        $"http={r.Http} wav={IsWav(r.Body)} seconds={seconds:F2}");
    Check(Math.Abs(neurons - expected) < 0.05, $"{name}-neurons",
        $"header={neurons:F2} chars*rate={expected:F2}");
    return (r.Body, neurons, seconds);
}

// Official rates (pricing page): aura-2-en 2727.27, aura-1 1363.64 Neurons/1k chars.
var en = await AuraAsync("aura2-en-en", "@cf/deepgram/aura-2-en", enText, 2727.27);
string enTranscript = await TranscribeAsync(en.Wav, "en");
Check(enTranscript.Contains("Taipei"), "aura2-en-en-transcript", $"\"{enTranscript}\"");

var zh2 = await AuraAsync("aura2-en-zh", "@cf/deepgram/aura-2-en", zhText, 2727.27);
string zh2Transcript = await TranscribeAsync(zh2.Wav, "zh");
bool zh2HasHan = zh2Transcript.Any(c => c is >= '\u4e00' and <= '\u9fff');
Check(zh2Transcript.Length > 0 && !zh2HasHan, "aura2-en-zh-romanized",
    $"transcript_has_han={zh2HasHan} sec_per_char={zh2.Seconds / zhText.Length:F3} " +
    $"vs_en={en.Seconds / enText.Length:F3}");

var zh1 = await AuraAsync("aura1-zh", "@cf/deepgram/aura-1", zhText, 1363.64);
string zh1Transcript = await TranscribeAsync(zh1.Wav, "zh");
Console.WriteLine($"aura1-zh transcript=\"{zh1Transcript}\"");

// What the daily free allocation (10,000 Neurons) buys at these rates.
Console.WriteLine(
    $"free_day aura-2-en_chars={Math.Floor(10_000 / 2.72727):N0} " +
    $"aura-1_chars={Math.Floor(10_000 / 1.36364):N0} " +
    $"melotts_audio_minutes_at_old_rate={Math.Floor(10_000 / 18.63):N0}");

Console.WriteLine($"summary pass={pass} fail={fail}");
return fail == 0 ? 0 : 1;
```

## 實際輸出

```text
melotts-zh http=410 elapsed_ms=922 body={"errors":[{"message":"AiError: Model has been deprecated: @cf/myshell-ai/melotts-v2 was deprecated on 2026-11-20. See the model catalog for alternatives: https://developers.cloudflare.com/workers-ai/models/ (156c93b6-becf-471f-8614-6c2660d64556)","code":5028}],"success":false,"result":{},"messages":[]}
PASS melotts-deprecated http=410 code5028=True
aura2-en-en model=@cf/deepgram/aura-2-en chars=51 http=200 bytes=170924 seconds=3.56 sec_per_char=0.070 neurons=139.09 elapsed_ms=2827
PASS aura2-en-en-audio http=200 wav=True seconds=3.56
PASS aura2-en-en-neurons header=139.09 chars*rate=139.09
  whisper neurons=2.77 elapsed_ms=2142 transcript="Hello, this is a speech synthesis test from Taipei."
PASS aura2-en-en-transcript "Hello, this is a speech synthesis test from Taipei."
aura2-en-zh model=@cf/deepgram/aura-2-en chars=19 http=200 bytes=422444 seconds=8.80 sec_per_char=0.463 neurons=51.82 elapsed_ms=6282
PASS aura2-en-zh-audio http=200 wav=True seconds=8.80
PASS aura2-en-zh-neurons header=51.82 chars*rate=51.82
  whisper neurons=6.84 elapsed_ms=2248 transcript="Mihau,Zhi,Xi,Yi,Zi,Taibei,Dijongwen,Yuyen,Hicheng,Xi,Xi"
PASS aura2-en-zh-romanized transcript_has_han=False sec_per_char=0.463 vs_en=0.070
aura1-zh model=@cf/deepgram/aura-1 chars=19 http=200 bytes=157752 seconds=3.29 sec_per_char=0.173 neurons=25.91 elapsed_ms=681
PASS aura1-zh-audio http=200 wav=True seconds=3.29
PASS aura1-zh-neurons header=25.91 chars*rate=25.91
  whisper neurons=2.55 elapsed_ms=2990 transcript="我会让你去台北上 我会让你去台北上"
aura1-zh transcript="我会让你去台北上 我会让你去台北上"
free_day aura-2-en_chars=3,666 aura-1_chars=7,333 melotts_audio_minutes_at_old_rate=536
summary pass=9 fail=0
```

## 替代路線

Cloudflare 免費池內目前沒有中文 TTS，這是結論而不是暫時缺貨的猜測：目錄與定價表都只剩 Aura。要免費中文語音，實際路線是自架開源模型。MeloTTS 本體仍在 GitHub 上，MIT 授權，中文模型支援中英混讀，官方宣稱 CPU 可即時推論；Kokoro-82M 是 Apache 授權的 open-weight 模型，`lang_code='z'` 支援 Mandarin，需要另外安裝 `misaki[zh]` 並選中文 voice。兩者都要自己承擔推論主機與維運，換來的是沒有逐字元計費、沒有下架風險。至於其他免綁卡的雲端中文 TTS API，我這次沒有找到能以官方文件確認免費額度的方案，就不列了。

我的取捨是：英文語音繼續用 Aura-2，免費額度內每天三千多字元對通知類場景夠用；中文語音不要用 Aura 硬撐，逐字拼音的聽感過不了任何正式產品的門檻，寧可自架 MeloTTS 或 Kokoro。尚未確認的是 Cloudflare 之後會不會補上新的中文 TTS 模型，目錄目前沒有跡象。

## Reference

- Cloudflare Workers AI pricing: https://developers.cloudflare.com/workers-ai/platform/pricing/
- Cloudflare Workers AI models: https://developers.cloudflare.com/workers-ai/models
- melotts model page: https://developers.cloudflare.com/workers-ai/models/melotts/
- aura-2-en model page: https://developers.cloudflare.com/workers-ai/models/aura-2-en/
- MeloTTS: https://github.com/myshell-ai/MeloTTS
- Kokoro: https://github.com/hexgrad/kokoro
- 查證日期：2026-12-28
