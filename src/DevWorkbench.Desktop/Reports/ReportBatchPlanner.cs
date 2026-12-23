using System.IO;
using System.Text;
using System.Text.Json;

namespace DevWorkbench.Desktop;

internal sealed record CodeReportBatch(string Input, string[] EvidenceIds, int RequestBytes, int InputTokens);

internal static class ReportBatchPlanner
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class BatchBuilder
    {
        public readonly StringBuilder Input = new();
        public readonly List<string> Ids = [];
        public long Tokens { get; private set; }
        public string? ProjectHeader { get; private set; }

        public void AddProject(string header, int tokens)
        {
            Input.Append(header);
            ProjectHeader = header;
            Tokens += tokens;
        }

        public void AddFile(string id, string prefix, string body, string suffix, int tokens)
        {
            Input.Append(prefix).Append(body).Append(suffix);
            Ids.Add(id);
            Tokens += tokens;
        }
    }

    internal static CodeReportBatch[] Plan(CodeReportSnapshot snapshot, AiReviewProfile profile, AiReviewModel model, string prompt,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var name = model.Id.Split('/')[^1].ToLowerInvariant();
        var tokenizer = AiTokenBudget.ForModel(model);
        var legacy = AiTokenBudget.IsLegacy(name);
        var known = legacy || name.StartsWith("gpt-4", StringComparison.Ordinal) || name.StartsWith("gpt-5", StringComparison.Ordinal)
            || name.Split('-')[0] is "o1" or "o3" or "o4";
        var promptTokens = tokenizer.CountTokens(prompt);
        // Count the messages after the transport JSON has been decoded. Allow extra space for
        // provider-specific tokenization when the model doesn't use a known OpenAI vocabulary.
        var available = (long)(model.ContextTokens ?? 64_000) - (model.MaxOutputTokens ?? 4096) - 1024 - promptTokens;
        if (!known) available -= Math.Max(0, available / 10);
        var batches = new List<CodeReportBatch>();
        var current = new BatchBuilder();
        BatchBuilder? previous = null;
        foreach (var project in snapshot.Projects)
        {
            var header = "Project " + JsonSerializer.Serialize(new
            {
                Project = project.Range.Path, Baseline = project.Pair.From, BaselineScope = project.Range.Baseline.Scope,
                Target = project.Pair.To, TargetScope = project.Range.Target.Scope
            }, Json) + "\n";
            var headerTokens = tokenizer.CountTokens(header);
            foreach (var file in project.Files)
            {
                token.ThrowIfCancellationRequested();
                if (file.Diff is not { } diff) continue;
                var fence = ReportMarkdown.MarkdownFence(diff);
                var suffix = "\n" + fence + "\n";
                var suffixTokens = tokenizer.CountTokens(suffix);
                string Prefix(int? part) => "File " + JsonSerializer.Serialize(new
                    { file.Id, Path = file.File.Label, Change = file.File.Status, Part = part }, Json) + "\n" + fence + "diff\n";

                var prefix = Prefix(null);
                var cost = tokenizer.CountTokens(prefix) + tokenizer.CountTokens(diff) + suffixTokens;
                if (headerTokens + cost <= available)
                {
                    Append(prefix, diff, cost, wholeFile: true);
                    continue;
                }

                // Keep whole files together unless a single file exceeds the model input budget.
                var offset = 0;
                for (var part = 1; offset < diff.Length; part++)
                {
                    token.ThrowIfCancellationRequested();
                    prefix = Prefix(part);
                    var wrapper = tokenizer.CountTokens(prefix) + suffixTokens;
                    var capacity = available - headerTokens - wrapper;
                    if (capacity <= 0) throw InsufficientContext();
                    var length = tokenizer.GetIndexByTokenCount(diff.AsSpan(offset), (int)capacity, out _, out _);
                    if (length <= 0) throw InsufficientContext();
                    var end = SafeEnd(diff, offset + length);
                    if (end <= offset) throw InsufficientContext();
                    var cut = PreferredEnd(diff, offset, end);
                    var fragment = diff[offset..cut];
                    Append(prefix, fragment, wrapper + tokenizer.CountTokens(fragment), wholeFile: false);
                    offset = cut;
                }

                void Append(string start, string body, int tokens, bool wholeFile)
                {
                    // Fill the preceding batch's unused space with whole files from the same project.
                    // Never move a continuation ahead of an earlier fragment.
                    if (wholeFile && previous is not null && previous.ProjectHeader == header && previous.Tokens + tokens <= available)
                    {
                        previous.AddFile(file.Id, start, body, suffix, tokens);
                        return;
                    }
                    if (headerTokens + tokens > available) throw InsufficientContext();
                    if (current.Tokens + (current.ProjectHeader == header ? 0 : headerTokens) + tokens > available)
                    {
                        FinishBatch(previous);
                        previous = current;
                        current = new BatchBuilder();
                    }
                    if (current.ProjectHeader != header)
                        current.AddProject(header, headerTokens);
                    current.AddFile(file.Id, start, body, suffix, tokens);
                }

                InvalidDataException InsufficientContext() =>
                    new(UiText.Format("模型可用输入空间不足，无法发送 {0} 的最小片段。请调低最大输出或增加上下文。", file.File.Label));
            }
        }
        FinishBatch(previous);
        FinishBatch(current);
        return batches.ToArray();

        void FinishBatch(BatchBuilder? batch)
        {
            if (batch is null || batch.Ids.Count == 0) return;
            token.ThrowIfCancellationRequested();
            var text = batch.Input.ToString();
            var bytes = AiProtocolRequest.Serialize(profile, model, text, prompt).Length;
            batches.Add(new(text, batch.Ids.ToArray(), bytes, promptTokens + tokenizer.CountTokens(text)));
        }
    }

    private static int SafeEnd(string text, int end) =>
        end < text.Length && (char.IsLowSurrogate(text[end]) || (text[end] == '\n' && text[end - 1] == '\r'))
            ? end - 1 : end;

    private static int PreferredEnd(string text, int start, int end)
    {
        if (end == text.Length) return end;
        var span = text.AsSpan(start, end - start);
        var hunk = span.LastIndexOf("\n@@ ", StringComparison.Ordinal);
        if (hunk >= span.Length / 2) return start + hunk + 1;
        var line = span.LastIndexOf('\n');
        return line >= 0 ? start + line + 1 : end;
    }
}
