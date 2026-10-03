using Microsoft.UI.Xaml;
using NAITool.Services;

namespace NAITool;

public sealed partial class MainWindow
{
    private readonly SemaphoreSlim _localGenerationUiSlots = new(2, 2);
    private readonly Dictionary<ApiAccount, (int Active, int Completed)> _localAccountActivity = new();
    private int _activeLocalGenerationCount;
    private int _localPreferredAccount;
    private int LocalGenerationConcurrency => Math.Clamp(ApiAccountRouter.UniqueAccounts(_settings.Accounts).Length, 1, 2);

    private async Task<bool> TryAcquireLocalGenerationSlotAsync()
    {
        if (_activeLocalGenerationCount >= LocalGenerationConcurrency || !await _localGenerationUiSlots.WaitAsync(0))
        {
            TxtStatus.Text = "当前账号都在生成中，请等待其中一个完成。";
            return false;
        }
        return true;
    }

    private void OnLocalGenerationActivity(ApiAccount account, bool started, bool completed)
    {
        _localAccountActivity.TryGetValue(account, out var state);
        _localAccountActivity[account] = (Math.Max(0, state.Active + (started ? 1 : -1)),
            state.Completed + (completed ? 1 : 0));
        RefreshLocalGenerationAccountStatus();
    }

    private void RefreshLocalGenerationAccountStatus()
    {
        if (TxtLocalGenerationAccounts == null || BtnLocalAccountOrder == null) return;
        var accounts = _settings.Accounts.Distinct().Where(a => a.Token.Length > 0).ToArray();
        TxtLocalGenerationAccounts.Text = string.Join("\n", accounts.Select((account, index) =>
        {
            _localAccountActivity.TryGetValue(account, out var state);
            string label = index < 2 ? ((char)('A' + index)).ToString() : (index + 1).ToString();
            string activity = !account.IsEnabled ? "未启用" : state.Active > 0 ? "生成中" : "空闲";
            string anlas = account.Info?.AnlasBalance?.ToString("N0") ?? "--";
            string quota = account.Info?.V5UsagePercent?.ToString() ?? "--";
            return $"{label}：{activity} · 完成 {state.Completed} · {anlas}◇ · V5 {quota}%";
        }));
        BtnLocalAccountOrder.Visibility = ApiAccountRouter.UniqueAccounts(accounts).Length > 1
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLocalAccountOrder(object sender, RoutedEventArgs e)
    {
        var accounts = ApiAccountRouter.UniqueAccounts(_settings.Accounts);
        if (accounts.Length < 2) return;
        _localPreferredAccount = (_localPreferredAccount + 1) % accounts.Length;
        _settings.Settings.ApiCallMode = ApiCallMode.RoundRobin;
        _naiService.PreferNextGenerationAccount(_localPreferredAccount);
        _settings.Save();
        TxtStatus.Text = $"生成顺序已切换：下次优先账号 {_localPreferredAccount + 1}。";
    }
}
