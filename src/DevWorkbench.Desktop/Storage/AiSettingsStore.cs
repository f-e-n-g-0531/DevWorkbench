using System.IO;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class AiSettingsStore(HostProfile profile)
{
    private string AiReviewPath { get; } = Path.Combine(profile.DataRoot, "desktop-ai-review.dat");

    internal AiReviewSettings Read() => ProtectedSettings.Read<AiReviewSettings>(AiReviewPath,
        UiText.Get("AI 审查配置损坏或无法解密，请重新配置。")) ?? new();

    internal void Save(AiReviewSettings settings) => ProtectedSettings.Write(AiReviewPath, settings);
}
