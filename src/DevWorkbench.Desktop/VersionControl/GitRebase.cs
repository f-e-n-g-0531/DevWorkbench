using System.IO;
using System.Text;

namespace DevWorkbench.Desktop;

internal sealed record RebaseCommit(string Id, string Subject);
internal sealed record RebasePlan(string Head, string Branch, string? Base, RebaseCommit[] Commits);
internal sealed record RebaseStep(string CommitId, string Action, string? Message = null);

internal static class GitRebase
{
    internal static async Task<RebasePlan> PlanRebaseAsync(VcsRepository repository, string? @base, CancellationToken token)
    {
        var state = await GitRepositoryState.ReadAsync(repository, token);
        if (state.Operation is not null || !state.HasCommit)
            throw new InvalidDataException(UiText.Get("请先完成当前操作，再整理提交。"));
        if (state.Branch.Length == 0)
            throw new InvalidDataException(UiText.Get("请先检出要整理的本地分支。"));
        if (@base is not null)
        {
            var ancestor = await RepositoryCommand.RunAsync(repository, token, "merge-base", "--is-ancestor", @base, state.Head);
            if (ancestor.ExitCode == 1)
                throw new InvalidDataException(UiText.Get("起点必须是当前 HEAD 的祖先。"));
            if (ancestor.ExitCode != 0)
                throw new IOException(ancestor.Error);
        }
        var range = @base is null ? state.Head : $"{@base}..{state.Head}";
        var merges = await RepositoryCommand.CheckedAsync(repository, token, "rev-list", "--max-count=1", "--merges", range);
        if (merges.Length > 0)
            throw new InvalidDataException(UiText.Get("该区间含有合并提交。请从合并之后的线性区间开始整理。"));
        var output = await RepositoryCommand.CheckedAsync(repository, token, "log", "-n", "201", "--reverse", "--no-show-signature", "--format=%H%x00%s", "-z", range);
        var commits = RepositoryHistory.GitRecords(output, 2).Select(fields => new RebaseCommit(fields[0], fields[1])).ToArray();
        if (commits.Length is 0 or > 200 || commits[^1].Id != state.Head)
            throw new InvalidDataException(UiText.Get("请选择包含 1 至 200 条待整理提交的起点。"));
        return new(state.Head, state.Branch, @base, commits);
    }

    internal static async Task<RebasePlan> PlanQuickRebaseAsync(VcsRepository repository, VcsCommit commit,
        string action, CancellationToken token)
    {
        var @base = commit.FirstParent;
        if (action is "squash" or "fixup")
        {
            if (@base is null)
                throw new InvalidDataException(UiText.Get("此提交没有可合并的父提交。"));
            var parent = await RepositoryCommand.CheckedAsync(repository, token, "rev-list", "--parents", "-n", "1", @base, "--");
            @base = parent.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault();
        }
        var plan = await PlanRebaseAsync(repository, @base, token);
        if (!plan.Commits.Any(row => row.Id == commit.Id))
            throw new InvalidDataException(UiText.Get("所选提交不在当前分支的变基范围内。"));
        return plan;
    }

    internal static async Task ExecuteRebaseAsync(VcsRepository repository, RebasePlan plan, RebaseStep[] steps,
        CancellationToken token)
    {
        var state = await GitRepositoryState.ReadAsync(repository, token);
        if (state.Operation is not null)
            throw new InvalidDataException(UiText.Get("请先完成当前操作，再整理提交。"));
        var work = await VcsReader.WorkingAsync(repository, token);
        if (work.Index?.Head != plan.Head || work.Index.Branch != plan.Branch
            || work.Changes.Any(file => file.Area != ChangeArea.Untracked))
            throw new InvalidDataException(UiText.Get("分支或工作目录已变化。请处理当前改动后重新发起变基。"));
        var range = plan.Base is null ? plan.Head : $"{plan.Base}..{plan.Head}";
        var revisions = await RepositoryCommand.CheckedAsync(repository, token, "rev-list", "--reverse", range, "--");
        var expected = revisions.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (!expected.SequenceEqual(plan.Commits.Select(commit => commit.Id)))
            throw new InvalidDataException(UiText.Get("变基计划与提交历史不一致，请重新选择范围。"));
        var firstAction = steps.FirstOrDefault(step => step.Action != "drop")?.Action;
        if (!steps.Select(step => step.CommitId).Order().SequenceEqual(plan.Commits.Select(commit => commit.Id).Order())
            || steps.Any(step => step.Action is not ("pick" or "drop" or "squash" or "fixup" or "reword" or "edit")
                || step.Action == "reword" && string.IsNullOrWhiteSpace(step.Message))
            || firstAction is "squash" or "fixup" || (firstAction is null && plan.Base is null))
            throw new InvalidDataException(UiText.Get("重排计划无效。合并操作需要前一条保留的提交，根提交变基需保留至少一条提交。"));

        var path = Path.Combine(Path.GetTempPath(), $"DevWorkbench-rebase-{Guid.NewGuid():N}.todo");
        try
        {
            await File.WriteAllLinesAsync(path, steps.SelectMany(TodoLines), token);
            var environment = new Dictionary<string, string>
            {
                ["DEVWORKBENCH_REBASE_TODO"] = path.Replace('\\', '/'),
                ["GIT_SEQUENCE_EDITOR"] = "sh -c 'cat \"$DEVWORKBENCH_REBASE_TODO\" > \"$1\"' --"
            };
            string[] start = plan.Base is { } baseCommit ? ["--", baseCommit] : ["--root"];
            await RepositoryCommand.CheckedAsync(repository, token, ["rebase", "--interactive", "--no-autostash", "--no-update-refs",
                "--no-rebase-merges", "--reapply-cherry-picks", "--empty=stop", .. start], environment);
        }
        finally
        {
            RepositoryCommand.DeleteTemporaryFile(path);
        }
    }

    private static IEnumerable<string> TodoLines(RebaseStep step)
    {
        if (step.Action != "reword")
        {
            yield return $"{step.Action} {step.CommitId}";
            yield break;
        }
        yield return $"pick {step.CommitId}";
        // The message travels with the todo so continuing after a conflict does not depend on the temp file.
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(step.Message!.ReplaceLineEndings("\n")));
        yield return $"exec printf '%s' '{encoded}' | base64 -d | git commit --amend --cleanup=verbatim --file -";
    }
}
