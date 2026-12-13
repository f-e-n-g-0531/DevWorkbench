using System.Globalization;
using System.IO;

namespace DevWorkbench.Desktop;

internal sealed class AiReviewModelEditor(AiReviewModel model)
{
    public string Id { get; set; } = model.Id;
    public string DisplayName { get; set; } = model.DisplayName;
    public string ContextTokens { get; set; } = (model.ContextTokens ?? 128000).ToString(CultureInfo.InvariantCulture);
    public string MaxOutputTokens { get; set; } = (model.MaxOutputTokens ?? 4096).ToString(CultureInfo.InvariantCulture);
    public string ReasoningEffort { get; set; } = model.ReasoningEffort;
    public bool SupportsImages { get; set; } = model.SupportsImages;

    public AiReviewModel ToModel()
    {
        var id = Id.Trim();
        if (id.Length == 0 || id.Length > 200 || id.Any(char.IsControl))
            throw new InvalidDataException(UiText.Get("模型 ID 不能为空且不能超过 200 个字符。"));
        return new(id, DisplayName.Trim(), PositiveInteger(ContextTokens), PositiveInteger(MaxOutputTokens),
            ReasoningEffort is "low" or "medium" or "high" ? ReasoningEffort : "", SupportsImages);
    }

    private static int? PositiveInteger(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            throw new InvalidDataException(UiText.Get("模型上下文和最大输出必须是正整数。"));
        return number;
    }

    public override string ToString() => string.IsNullOrWhiteSpace(DisplayName) ? Id : $"{DisplayName} ({Id})";
}
