# [C#] Free Chinese TTS on Cloudflare is gone: what Aura does with Chinese text after MeloTTS

![cover](assets/cover.png)

Workers AI used to have a Chinese-capable TTS model, `@cf/myshell-ai/melotts`. After its deprecation on 2026-11-20, the catalog's TTS section is only Deepgram Aura (aura-1 and aura-2-en for English, aura-2-es for Spanish), and the officially suggested replacement is aura-2-en. I wanted to verify two things: that the deprecated model really errors out, and what the English Aura models do when fed Traditional Chinese — error, skip the Chinese, or read it anyway. To judge the output without listening, the generated WAV goes back through `@cf/openai/whisper-large-v3-turbo` and the transcript is printed.

Measurements ran against the production API on an existing test account, with self-written sample text and credentials read from environment variables only.

## Findings

MeloTTS is really gone: HTTP 410, error code 5028, with the deprecation date in the message. Aura-2 fed Chinese neither errors nor skips; it reads character by character in pinyin-like pronunciation. 19 characters produced 8.80 seconds of audio, 0.463 s/char versus 0.070 s/char for English. Whisper heard "Mihau,Zhi,Xi,Yi,Zi,Taibei,Dijongwen,Yuyen,Hicheng,Xi,Xi" — syllables roughly matching the source, with no tones and no connected speech. Aura-1 is half the price and normal speed (0.173 s/char) but reads the wrong content entirely; Whisper transcribed an unrelated sentence repeated twice. Neither is a usable Chinese TTS; they just fail differently — Aura-2 slow but recognizable, Aura-1 fast but untrustworthy.

On cost, Aura Neuron billing is exactly proportional to character count: the `cf-ai-neurons` response header matched the official rate times characters to the cent (51 chars → 139.09, 19 chars → 51.82 / 25.91), with no fixed overhead. Official pricing: 10,000 free Neurons per day resetting at 00:00 UTC, overage US$0.011/1,000 Neurons; aura-2-en US$0.030 per 1k characters (2,727.27 Neurons), aura-1 US$0.015 per 1k characters (1,363.64 Neurons), and the deprecated MeloTTS was US$0.0002 per audio minute (18.63 Neurons). The free allocation therefore buys about 3,666 Aura-2 characters or 7,333 Aura-1 characters a day; in the MeloTTS era the same allocation was roughly 536 audio minutes.

## Code

Environment: .NET SDK 11.0.101, TargetFramework net11.0, project under `src/ChineseTtsLab`, generated WAV files written to `out/` in the working directory.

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

## Actual output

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

## Alternatives

There is currently no Chinese TTS inside Cloudflare's free pool; both the catalog and the pricing table list only Aura. The practical free route is self-hosting an open model. MeloTTS itself is still on GitHub under MIT, its Chinese model handles mixed Chinese-English text, and upstream claims real-time CPU inference. Kokoro-82M is an Apache-licensed open-weight model with Mandarin support via `lang_code='z'`, requiring the extra `misaki[zh]` install and a Chinese voice. Both mean running your own inference host, in exchange for no per-character billing and no deprecation risk. I did not find another no-card cloud Chinese TTS API whose free tier I could confirm from official docs, so none is listed.

My call: keep Aura-2 for English, where ~3,600 free characters a day covers notification-style use; do not force Aura to read Chinese, the character-by-character pinyin delivery will not pass any production bar — self-host MeloTTS or Kokoro instead. Whether Cloudflare adds a new Chinese TTS model later is unconfirmed; the catalog shows no sign of one.

## Reference

- Cloudflare Workers AI pricing: https://developers.cloudflare.com/workers-ai/platform/pricing/
- Cloudflare Workers AI models: https://developers.cloudflare.com/workers-ai/models
- melotts model page: https://developers.cloudflare.com/workers-ai/models/melotts/
- aura-2-en model page: https://developers.cloudflare.com/workers-ai/models/aura-2-en/
- MeloTTS: https://github.com/myshell-ai/MeloTTS
- Kokoro: https://github.com/hexgrad/kokoro
- Checked: 2026-12-28
