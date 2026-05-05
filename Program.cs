using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using System.Diagnostics;

namespace YmlFastTranslator
{
    class Program
    {
        static string SelectedModel = "ministral-3:14b-cloud";
        const string OllamaUrl = "https://ollama.com/api/generate";
        static string ApiKey = "";

        static readonly HttpClient client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        static string targetLangName = "";
        static string sourceLangName = "";
        static string targetHeader = "";
        static string sourceRootPath = "";
        static string targetRootPath = "";

        const int BatchSize = 10;
        const int SmallWordLimit = 20;
        const int MaxParallel = 2;
        const int MaxRetriesPerRequest = 2;
        const int RequestTimeoutSeconds = 40;

        static async Task Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            Console.Write("Enter your Ollama API key: ");
            string userApiKey = Console.ReadLine()?.Trim();
            if (string.IsNullOrWhiteSpace(userApiKey))
            {
                Console.WriteLine("API key is required. Press any key to exit.");
                Console.ReadKey();
                return;
            }
            ApiKey = userApiKey;

            client.DefaultRequestHeaders.Clear();
            client.DefaultRequestHeaders.Add("Authorization", $"Bearer {ApiKey}");

            Console.WriteLine("=== Paradox YML Translator ===");
            Console.WriteLine("1. ministral-3:14b-cloud");
            Console.WriteLine("2. gemma4:31b-cloud");
            Console.WriteLine("3. qwen2.5:1.5b");
            Console.Write("Select model (1-3, default 1): ");
            string modelChoice = Console.ReadLine();
            if (modelChoice == "2") SelectedModel = "gemma4:31b-cloud";
            else if (modelChoice == "3") SelectedModel = "qwen2.5:1.5b";

            Console.WriteLine($"\n[INFO] Model: {SelectedModel} | Timeout: {RequestTimeoutSeconds}s");

            string[] languages = { "braz_por", "english", "french", "german", "japanese", "korean", "polish", "russian", "simp_chinese", "spanish", "turkish" };
            for (int i = 0; i < languages.Length; i++) Console.WriteLine($"{i + 1}. {languages[i]}");
            Console.Write("\nTarget language number: ");
            if (!int.TryParse(Console.ReadLine(), out int num) || num < 1 || num > languages.Length) return;
            targetLangName = languages[num - 1];
            targetHeader = "l_" + targetLangName + ":";

            Console.Write("Source folder path: ");
            sourceRootPath = Console.ReadLine()?.Trim('\"', ' ');
            if (string.IsNullOrEmpty(sourceRootPath) || !Directory.Exists(sourceRootPath)) return;

            sourceLangName = Path.GetFileName(sourceRootPath.TrimEnd(Path.DirectorySeparatorChar));
            DirectoryInfo parentDir = Directory.GetParent(sourceRootPath);
            targetRootPath = Path.Combine(parentDir?.FullName ?? sourceRootPath + "_out", targetLangName);
            Directory.CreateDirectory(targetRootPath);

            var watch = Stopwatch.StartNew();
            await ProcessDirectoryRecursiveAsync(sourceRootPath);
            watch.Stop();

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"\n=== FINISHED! Total time: {watch.Elapsed:mm\\:ss} ===");
            Console.ResetColor();
            Console.ReadKey();
        }

        static async Task ProcessDirectoryRecursiveAsync(string currentSourceDir)
        {
            string relativePath = Path.GetRelativePath(sourceRootPath, currentSourceDir);
            string currentTargetDir = Path.Combine(targetRootPath, relativePath);
            Directory.CreateDirectory(currentTargetDir);

            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"\n[FOLDER] {relativePath}");
            Console.ResetColor();

            foreach (string sourceFile in Directory.GetFiles(currentSourceDir, "*.yml"))
            {
                string newFileName = Path.GetFileName(sourceFile).Replace("l_" + sourceLangName, "l_" + targetLangName);
                await ProcessFileAsync(sourceFile, Path.Combine(currentTargetDir, newFileName));
            }

            foreach (string subDir in Directory.GetDirectories(currentSourceDir))
                await ProcessDirectoryRecursiveAsync(subDir);
        }

        static bool IsOnlySystemTokens(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return true;
            string cleaned = Regex.Replace(text, @"\$[^$]+\$", "");
            cleaned = Regex.Replace(cleaned, @"\[[^\]]+\]", "");
            cleaned = Regex.Replace(cleaned, @"£[^£]+£", "");
            cleaned = Regex.Replace(cleaned, @"\\n", " ");
            cleaned = Regex.Replace(cleaned, @"[\d\s\p{P}]", "");
            return !cleaned.Any(char.IsLetter);
        }

        static void LogTranslation(string original, string translated)
        {
            lock (Console.Out)
            {
                Console.WriteLine(new string('-', 20));
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.WriteLine($"ORIG: {original}");
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"TRAN: {translated}");
                Console.ResetColor();
            }
        }

        static async Task<string> PostWithRetryAsync(string prompt, string contextInfo)
        {
            int attempts = 0;
            while (attempts <= MaxRetriesPerRequest)
            {
                var payload = new { model = SelectedModel, prompt, stream = false };
                var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(RequestTimeoutSeconds));
                    var response = await client.PostAsync(OllamaUrl, content, cts.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        string body = await response.Content.ReadAsStringAsync();
                        using var doc = JsonDocument.Parse(body);
                        return doc.RootElement.GetProperty("response").GetString();
                    }
                }
                catch (OperationCanceledException)
                {
                    Console.WriteLine($"⏳ Timeout for {contextInfo}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"❌ Error for {contextInfo}: {ex.Message}");
                }

                attempts++;
                if (attempts <= MaxRetriesPerRequest)
                    await Task.Delay(1000 * attempts);
            }
            return null;
        }

        static async Task<Dictionary<int, string>> TranslateBatchAsync(List<(int index, string key, string value)> batch)
        {
            var results = new Dictionary<int, string>();
            var texts = batch.Select(x => x.value).ToList();

            // НОВЫЙ ПРОМПТ НА АНГЛИЙСКОМ
            string prompt = $"Translate these game strings to {targetLangName}. " +
                            "Return ONLY a JSON array: [\"tr1\", \"tr2\", ...]. " +
                            "IMPORTANT RULES:\n" +
                            "1. NEVER translate anything inside square brackets [...], dollar signs $...$, or pound signs £...£. Keep them exactly as is.\n" +
                            "2. If a string is a single word and contains @, [, ], _, &, /, \\, |, $, or is enclosed in quotes — leave it unchanged.\n" +
                            "3. Preserve all \\n, tags, and special markers. Translate only human-readable text outside markers.\n\n" +
                            $"Strings: {JsonSerializer.Serialize(texts)}";

            string response = await PostWithRetryAsync(prompt, $"Batch({batch.Count})");

            if (!string.IsNullOrEmpty(response))
            {
                try
                {
                    string jsonPart = Regex.Match(response, @"\[.*\]", RegexOptions.Singleline).Value;
                    var translations = JsonSerializer.Deserialize<List<string>>(jsonPart);
                    if (translations != null && translations.Count == batch.Count)
                    {
                        for (int i = 0; i < translations.Count; i++)
                        {
                            string t = translations[i].Trim('\"');
                            results[batch[i].index] = $"{batch[i].key}\"{t}\"";
                            LogTranslation(batch[i].value, t);
                        }
                        return results;
                    }
                }
                catch { }
            }

            foreach (var item in batch)
            {
                var single = await TranslateSingleAsync(item.index, item.key, item.value);
                if (single.ContainsKey(item.index)) results[item.index] = single[item.index];
            }
            return results;
        }

        static async Task<Dictionary<int, string>> TranslateSingleAsync(int index, string key, string value)
        {
            var res = new Dictionary<int, string>();

            // Очищаем значение от лишних пробелов для проверки (но не меняем оригинал)
            string cleanValue = value.Trim();

            // НОВЫЙ ПРОМПТ НА АНГЛИЙСКОМ для одиночного перевода
            string prompt = $"Translate this game text to {targetLangName}. " +
                            "Return ONLY the translation, no quotes, no explanations.\n" +
                            "IMPORTANT RULES:\n" +
                            "1. NEVER translate anything inside square brackets [...], dollar signs $...$, or pound signs £...£. Keep them exactly as is.\n" +
                            "2. If the entire text is a single word and contains @, [, ], _, &, /, \\, |, $, or is enclosed in quotes — leave it unchanged.\n" +
                            "3. Preserve all \\n, tags, and special markers. Translate only human-readable text outside markers.\n\n" +
                            $"Text: {cleanValue}";

            string translated = await PostWithRetryAsync(prompt, $"Line {index}");
            if (!string.IsNullOrEmpty(translated))
            {
                string t = translated.Trim(' ', '\"');
                res[index] = $"{key}\"{t}\"";
                LogTranslation(value, t);
            }
            return res;
        }

        static async Task ProcessFileAsync(string sourcePath, string targetPath)
        {
            Console.WriteLine($"\n📄 FILE: {Path.GetFileName(sourcePath)}");
            string[] lines = File.ReadAllLines(sourcePath);
            string[] resultLines = new string[lines.Length];
            var tasks = new List<Func<Task<Dictionary<int, string>>>>();
            var smallBatch = new List<(int index, string key, string value)>();
            var pendingMap = new Dictionary<int, (string k, string v)>();

            bool isFirstLine = true;
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                if (string.IsNullOrWhiteSpace(raw) || raw.TrimStart().StartsWith("#")) { resultLines[i] = raw; continue; }
                if (isFirstLine) { resultLines[i] = targetHeader; isFirstLine = false; continue; }

                int firstQuote = raw.IndexOf('\"');
                if (firstQuote != -1)
                {
                    string keyPart = raw.Substring(0, firstQuote);
                    int lastQuote = raw.LastIndexOf('\"');
                    string val = (lastQuote > firstQuote) ? raw.Substring(firstQuote + 1, lastQuote - firstQuote - 1) : "";

                    if (IsOnlySystemTokens(val)) { resultLines[i] = $"{keyPart}\"{val}\""; continue; }

                    pendingMap[i] = (keyPart, val);
                    if (val.Length < 120 && !val.Contains('\"'))
                    {
                        smallBatch.Add((i, keyPart, val));
                        if (smallBatch.Count >= BatchSize)
                        {
                            var b = smallBatch.ToList();
                            tasks.Add(() => TranslateBatchAsync(b));
                            smallBatch.Clear();
                        }
                    }
                    else tasks.Add(() => TranslateSingleAsync(i, keyPart, val));
                }
                else resultLines[i] = raw;
            }
            if (smallBatch.Count > 0) tasks.Add(() => TranslateBatchAsync(smallBatch.ToList()));

            var results = new ConcurrentDictionary<int, string>();
            await Parallel.ForEachAsync(tasks, new ParallelOptions { MaxDegreeOfParallelism = MaxParallel }, async (t, _) =>
            {
                var d = await t();
                foreach (var kv in d) results.TryAdd(kv.Key, kv.Value);
            });

            for (int i = 0; i < resultLines.Length; i++)
            {
                if (resultLines[i] == null)
                {
                    if (results.TryGetValue(i, out var tr)) resultLines[i] = tr;
                    else if (pendingMap.TryGetValue(i, out var orig)) resultLines[i] = $"{orig.k}\"{orig.v}\"";
                }
            }
            await File.WriteAllLinesAsync(targetPath, resultLines, new UTF8Encoding(true));
        }
    }
}