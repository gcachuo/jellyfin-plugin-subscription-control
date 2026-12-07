using System;
using System.Collections.Generic;
using EasyMovie.Plugin.Configuration;
using MediaBrowser.Controller.Entities;

namespace EasyMovie.Plugin.Playback;

public interface IPrerollVideoLibraryService
{
    bool IsPluginVideo(string? path, PluginConfiguration config);
    BaseItem? GetOrCreateLibraryItem(string path);
    IReadOnlyList<Guid> GetIndexedPluginVideoIds(PluginConfiguration config);
    void WarmUp(PluginConfiguration config);
}
