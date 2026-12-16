using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using SteamShim.Shell.Desktop;

namespace SteamShim.Shell.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>Notifies all properties as changed ( null property name ).</summary>
    protected void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Raise(name);
        return true;
    }

    /// <summary>Set with a changed-notification callback ( used for derived state ).</summary>
    protected bool Set<T>(ref T field, T value, Action onChanged, [CallerMemberName] string? name = null)
    {
        if (!Set(ref field, value, name))
        {
            return false;
        }

        onChanged();
        return true;
    }
}

/// <summary>An Avalonia-friendly command (no WPF CommandManager required).</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?>? execute;
    private readonly Func<object?, Task>? runAsync;
    private readonly Func<bool>? allowed;
    private bool running;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute) { }

    public RelayCommand(Action<object?> execute, Func<bool>? canExecute = null)
    {
        this.execute = execute;
        allowed = canExecute;
    }

    private RelayCommand(Func<object?, Task> runAsync, Func<bool>? canExecute)
    {
        this.runAsync = runAsync;
        allowed = canExecute;
    }

    public static RelayCommand Async(Func<Task> execute, Func<bool>? canExecute = null) =>
        new(_ => execute(), canExecute);

    public static RelayCommand Async(Func<object?, Task> execute, Func<bool>? canExecute = null) =>
        new(execute, canExecute);

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !running && (allowed?.Invoke() ?? true);

    public void Execute(object? parameter)
    {
        if (runAsync != null)
            _ = ObserveAsync(parameter);
        else if (CanExecute(parameter))
            execute!(parameter);
    }

    // Only the ICommand boundary is fire-and-forget. Programmatic callers can
    // await execution and observe cancellation or exceptions directly.
    private async Task ObserveAsync(object? parameter)
    {
        try
        {
            await ExecuteAsync(parameter);
        }
        catch (Exception error)
        {
            DesktopInfo.Record("desktop-command", error);
        }
    }

    internal async Task ExecuteAsync(object? parameter = null)
    {
        if (!CanExecute(parameter))
            return;
        if (runAsync == null)
        {
            execute!(parameter);
            return;
        }

        running = true;
        try
        {
            RaiseCanExecuteChanged();
            await runAsync(parameter);
        }
        finally
        {
            running = false;
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
