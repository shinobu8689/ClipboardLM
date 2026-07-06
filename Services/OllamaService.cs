using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace ClipboardLM.Services;

// Talks to a locally running Ollama server (http://localhost:11434) to tag,
// title, and summarize/describe newly captured entries.
public class OllamaService
{
    private const string Endpoint = "http://localhost:11434/api/generate";
    private const string TagsEndpoint = "http://localhost:11434/api/tags";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };

    // Backs the Text/Image model dropdowns so they reflect whatever's
    // actually pulled locally instead of a fixed guess.
    public async Task<List<string>> ListModelsAsync()
    {
        using var response = await Http.GetAsync(TagsEndpoint);
        response.EnsureSuccessStatusCode();

        string body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);

        var names = new List<string>();
        if (doc.RootElement.TryGetProperty("models", out var models))
        {
            foreach (JsonElement model in models.EnumerateArray())
            {
                if (model.TryGetProperty("name", out var nameProp) && nameProp.GetString() is string name)
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }

    // existingTags lets the model reuse a tag already in use elsewhere in the
    // library instead of inventing near-duplicates (e.g. "To-do list" vs
    // "Tasks") for similar content. Image entries don't go through here -
    // they're always tagged "Image" by the caller instead (see
    // MainWindow.SummarizeEntryAsync).
    public async Task<(string Title, string Tag, string Summary)> SummarizeTextAsync(string text, string model, IReadOnlyCollection<string> existingTags)
    {
        string tagInstruction = existingTags.Count > 0
            ? "a short 1-3 word category label for this content. Existing tags already in use: " +
              $"{string.Join(", ", existingTags)}. If one of these fits, reuse it exactly as written " +
              "(same spelling and case); only propose a new tag if none of them fit"
            : "a short 1-3 word category label for this content";

        string summaryInstruction =
            "a summary of it, written as plain text using \\n to separate lines, in exactly this shape: " +
            "a first line with one short phrase naming what the content actually is (not a restatement " +
            "of the title, and with no label or prefix in front of it - just the phrase itself); then " +
            "2-5 bullet lines (each its own \"- \" line, no heading in front of them) pulling out " +
            "concrete specifics - names, numbers, dates, decisions, blockers, whatever is actually in " +
            "the text; then, only if the text implies follow-up work, a line reading \"ACTION ITEMS:\" " +
            "followed by bullet lines for each one (omit this whole section, and that heading, if there " +
            "are none). Do not label or prefix the first line or the bullet list - \"ACTION ITEMS:\" is " +
            "the only heading allowed to appear. Every bullet must reference an actual detail from the " +
            "text - never generic filler like 'discusses a topic'";

        string prompt =
            "Read the following captured text and reply with strictly one JSON object with three " +
            "fields: \"title\" (a short, glanceable title of at most 6 words that captures the gist " +
            $"at a glance), \"tag\" ({tagInstruction}), and \"summary\" ({summaryInstruction}). Do not " +
            "include any text outside the JSON object.\n\n" +
            $"Text:\n{text}";

        string raw = await RunRawAsync(model, prompt, imageBase64: null);
        return ParseTitleTagSummary(raw);
    }

    public async Task<string> DescribeImageAsync(BitmapSource? image, string model)
    {
        if (image == null)
        {
            return "(no image data available to describe)";
        }

        string prompt =
            "Look at this image and reply with a single concise sentence describing what it shows. " +
            "Reply with only that sentence and nothing else.";

        string raw = await RunRawAsync(model, prompt, EncodePng(image));
        return raw.Trim();
    }

    // Rolls several entries' summaries (all sharing one tag) up into a full
    // written report. Used for the per-tag rollup shown when a tag tab is
    // clicked - the individual entries themselves are listed separately by
    // the caller, so this only needs to produce the narrative portion.
    public async Task<string> SummarizeGroupAsync(string tag, IReadOnlyCollection<string> summaries, string model)
    {
        string bullets = string.Join("\n", summaries.Select(s => $"- {s}"));
        string prompt =
            $"Here are short summaries of every captured note tagged \"{tag}\":\n\n{bullets}\n\n" +
            "Write a report covering this whole group of notes, structured as plain text with exactly " +
            "these three labeled sections, each label in capital letters on its own line followed by " +
            "2-5 bullet lines (each its own \"- \" line):\n\n" +
            "OVERVIEW: how many entries this covers and what the group is about as a whole.\n" +
            "COMMON THEMES: patterns or topics shared across multiple entries - name specific entries " +
            "where it helps.\n" +
            "NOTABLE: anything that stands out as unusual, urgent, or an outlier compared to the rest " +
            "of the group.\n\n" +
            "Every bullet must be concrete and reference actual names, numbers, dates, or details from " +
            "the notes - never generic filler. Reply with only the three sections and their bullets, no " +
            "preamble, no closing remarks.";

        string raw = await RunRawAsync(model, prompt, imageBase64: null);
        return raw.Trim();
    }

    private static string EncodePng(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return Convert.ToBase64String(stream.ToArray());
    }

    private async Task<string> RunRawAsync(string model, string prompt, string? imageBase64)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["prompt"] = prompt,
            ["stream"] = false,
        };
        if (imageBase64 != null)
        {
            payload["images"] = new[] { imageBase64 };
        }

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await Http.PostAsync(Endpoint, content);
        response.EnsureSuccessStatusCode();

        string body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("response", out var respProp) ? respProp.GetString() ?? "" : "";
    }

    // Models are asked for strict JSON but not all of them comply exactly, so
    // this pulls out the first {...} span it can find instead of assuming
    // the whole response is clean JSON.
    private static (string Title, string Tag, string Summary) ParseTitleTagSummary(string raw)
    {
        int start = raw.IndexOf('{');
        int end = raw.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw[start..(end + 1)]);
                string title = doc.RootElement.TryGetProperty("title", out var ti) ? ti.GetString() ?? "" : "";
                string tag = doc.RootElement.TryGetProperty("tag", out var t) ? t.GetString() ?? "Uncategorized" : "Uncategorized";
                string summary = doc.RootElement.TryGetProperty("summary", out var s) ? s.GetString() ?? raw.Trim() : raw.Trim();
                return (title, tag, summary);
            }
            catch (JsonException)
            {
                // Fall through and hand back the raw text below.
            }
        }

        return ("", "Uncategorized", raw.Trim());
    }
}
