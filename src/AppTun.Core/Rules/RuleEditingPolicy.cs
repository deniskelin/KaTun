using AppTun.Core.Runtime;

namespace AppTun.Core.Rules;

public static class RuleEditingPolicy
{
    public static bool CanModify(RuntimeState state) =>
        state is RuntimeState.Stopped or RuntimeState.Faulted or RuntimeState.Running;

    public static bool CanEdit(RuntimeState state, int selectedCount) =>
        CanModify(state) && selectedCount == 1;
}
