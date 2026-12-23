using System.Threading.Tasks;
using Desktop.Models;
using Desktop.Services.Interfaces;
using Desktop.Services.Video;

namespace Desktop.Commands.Input;

internal sealed class MouseMoveCommand : IAppCommand
{
    private readonly IMouseService _mouse;
    private readonly MouseMovePayload _args;
    private readonly PictureSize? _picture;

    public MouseMoveCommand(IMouseService mouse, MouseMovePayload args, PictureSize? picture)
    {
        _mouse = mouse;
        _args = args;
        _picture = picture;
    }

    public Task<object?> ExecuteAsync()
    {
        _mouse.MoveTo(_args.X, _args.Y, _picture);
        return Task.FromResult<object?>(null);
    }
}
