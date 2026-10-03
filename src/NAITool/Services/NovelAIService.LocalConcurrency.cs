namespace NAITool.Services;

public partial class NovelAIService
{
    private readonly Dictionary<string, SemaphoreSlim> _localGenerationSlots = new(StringComparer.Ordinal);
    public event Action<ApiAccount, bool, bool>? GenerationActivityChanged;

    public void PreferNextGenerationAccount(int index) => _accountRouter.PreferNext(_settings.Accounts, index);

    private async Task<GenerationLease> AcquireGenerationLeaseAsync(ApiAccount account, CancellationToken ct)
    {
        SemaphoreSlim slot;
        lock (_localGenerationSlots)
        {
            if (!_localGenerationSlots.TryGetValue(account.Token, out slot!))
                _localGenerationSlots.Add(account.Token, slot = new SemaphoreSlim(1, 1));
        }
        await slot.WaitAsync(ct);
        GenerationActivityChanged?.Invoke(account, true, false);
        return new GenerationLease(slot, () => GenerationActivityChanged?.Invoke(account, false, false),
            () => GenerationActivityChanged?.Invoke(account, false, true));
    }

    private sealed class GenerationLease(SemaphoreSlim slot, Action failed, Action succeeded) : IDisposable
    {
        public bool Completed { get; set; }
        public void Dispose()
        {
            try { if (Completed) succeeded(); else failed(); }
            finally { slot.Release(); }
        }
    }
}
