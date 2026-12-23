using Microsoft.ML.Tokenizers;

namespace DevWorkbench.Desktop;

internal static class AiTokenBudget
{
    private static readonly Lazy<TiktokenTokenizer> O200k = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));
    private static readonly Lazy<TiktokenTokenizer> Cl100k = new(() => TiktokenTokenizer.CreateForEncoding("cl100k_base"));

    internal static bool IsLegacy(string id) => id.StartsWith("gpt-3.5", StringComparison.Ordinal) || id == "gpt-4"
        || id.StartsWith("gpt-4-", StringComparison.Ordinal);

    internal static TiktokenTokenizer ForModel(AiReviewModel model) =>
        (IsLegacy(model.Id.Split('/')[^1].ToLowerInvariant()) ? Cl100k : O200k).Value;
}
