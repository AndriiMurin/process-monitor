using ProcPilot.Application.Interfaces;
using ProcPilot.Desktop.Infrastructure;

namespace ProcPilot.Desktop.ViewModels;

public sealed class BlockedProcessRowViewModel : ViewModelBase
{
    private readonly IBlockedProcessService _service;
    private bool _isEnabled;
    private bool _isBusy;

    public BlockedProcessRowViewModel(int id, string processName, bool isEnabled, IBlockedProcessService service)
    {
        Id = id;
        ProcessName = processName;
        _isEnabled = isEnabled;
        _service = service ?? throw new ArgumentNullException(nameof(service));
    }

    public int Id { get; }

    public string ProcessName { get; }

    public bool IsEnabled
    {
        get => _isEnabled;
        private set => SetProperty(ref _isEnabled, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public async Task SetEnabledAsync(bool isEnabled, CancellationToken cancellationToken = default)
    {
        if (IsBusy || isEnabled == IsEnabled)
        {
            return;
        }

        IsBusy = true;
        try
        {
            if (await _service.SetEnabledAsync(Id, isEnabled, cancellationToken))
            {
                IsEnabled = isEnabled;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }
}
