using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;

namespace EasyMovie.Plugin.Playback;

public interface IPrerollMainItemWarmupService
{
    bool TriggerWarmUp(BaseItem item, User user);
}
