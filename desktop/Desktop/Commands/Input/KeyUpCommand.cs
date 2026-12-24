using System.Threading.Tasks;
using Desktop.Models;
using Desktop.Services.Interfaces;

namespace Desktop.Commands.Input;

internal sealed class KeyUpCommand : IAppCommand
{
    private readonly IKeyboardService _keyboard;
    private readonly InputStateTracker _tracker;
    private readonly KeyPayload _args;
    private readonly InputSource _source;

    public KeyUpCommand(IKeyboardService keyboard, InputStateTracker tracker, KeyPayload args, InputSource source)
    {
        _keyboard = keyboard;
        _tracker = tracker;
        _args = args;
        _source = source;
    }

    public Task<object?> ExecuteAsync()
    {
        _tracker.KeyUp((ushort)_args.Key, _keyboard, _source);
        return Task.FromResult<object?>(null);
    }
}
