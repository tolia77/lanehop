using System.Threading.Tasks;
using Desktop.Models;
using Desktop.Services.Interfaces;

namespace Desktop.Commands.Input;

internal sealed class MouseDownCommand : IAppCommand
{
    private readonly IMouseService _mouse;
    private readonly InputStateTracker _tracker;
    private readonly MouseButtonPayload _args;

    public MouseDownCommand(IMouseService mouse, InputStateTracker tracker, MouseButtonPayload args)
    {
        _mouse = mouse;
        _tracker = tracker;
        _args = args;
    }

    public Task<object?> ExecuteAsync()
    {
        _tracker.MouseDown(_args.Button, _mouse);
        return Task.FromResult<object?>(null);
    }
}
