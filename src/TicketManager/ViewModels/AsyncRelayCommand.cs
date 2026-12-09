using System;
using System.Threading.Tasks;
using System.Windows.Input;

namespace TicketManager.ViewModels;

/// <summary>
/// 异步命令：执行期间自动禁用自身（防连点），并统一捕获异常写 error.log，
/// 避免 async void 命令里未处理异常把进程带到 DispatcherUnhandledException（UI 虽被兜住，但用户看不到失败原因）。
/// </summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<object?, Task> _execute;
    private readonly Func<object?, bool>? _canExecute;
    private bool _isExecuting;

    public AsyncRelayCommand(Func<object?, Task> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute == null ? null : _ => canExecute())
    {
    }

    /// <summary>
    /// 转发到 WPF 的 CommandManager：Button 只认它的 RequerySuggested 来重查 CanExecute。
    /// 之前这里是普通事件且从不触发，导致“发送”按钮在输入框填满后仍一直灰着。
    /// </summary>
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => !_isExecuting && (_canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _isExecuting = true;
        RaiseCanExecuteChanged();
        try
        {
            await _execute(parameter);
        }
        catch (Exception ex)
        {
            App.Log("AsyncRelayCommand", ex);
        }
        finally
        {
            _isExecuting = false;
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CommandManager.InvalidateRequerySuggested();
}
