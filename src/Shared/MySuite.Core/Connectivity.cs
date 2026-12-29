namespace MySuite.Core;

public interface IConnectivity
{
    bool IsOnline { get; }

    /// <summary>Raised, on any thread, whenever <see cref="IsOnline"/> changes.</summary>
    event Action? Changed;
}

/// <summary>A connectivity source that is set by hand: for tests, and for tools that assume a network.</summary>
public sealed class ManualConnectivity(bool isOnline = true) : IConnectivity
{
    private volatile bool _isOnline = isOnline;

    public bool IsOnline
    {
        get => _isOnline;
        set
        {
            if (_isOnline == value) return;
            _isOnline = value;
            Changed?.Invoke();
        }
    }

    public event Action? Changed;
}
