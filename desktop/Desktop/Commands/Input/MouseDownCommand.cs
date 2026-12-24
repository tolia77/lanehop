using System.Threading.Tasks;
using Desktop.Models;
using Desktop.Services.Interfaces;

namespace Desktop.Commands.Input;

internal sealed class MouseDownCommand : IAppCommand
{
    private readonly IMouseService _mouse;
    private readonly InputStateTracker _tracker;
    private readonly MouseButtonPayload _args;
    private readonly InputSource _source;

    public MouseDownCommand(IMouseService mouse, InputStateTracker tracker, MouseButtonPayload args, InputSource source)
    {
        _mouse = mouse;
        _tracker = tracker;
        _args = args;
        _source = source;
    }

    public Task<object?> ExecuteAsync()
    {
        _tracker.MouseDown(_args.Button, _mouse, _source);
        return Task.FromResult<object?>(null);
    }
}
