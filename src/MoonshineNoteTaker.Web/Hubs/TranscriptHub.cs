using Microsoft.AspNetCore.SignalR;

namespace MoonshineNoteTaker.Web.Hubs;

/// <summary>
/// SignalR hub for real-time transcript updates between server and browser UI.
/// </summary>
public sealed class TranscriptHub : Hub
{
    /// <summary>Called by the client to start a recording session.</summary>
    public async Task StartRecording(bool captureMic, bool captureSystem)
    {
        // Resolved by the RecordingService registered in DI
        var service = Context.GetHttpContext()!.RequestServices.GetRequiredService<RecordingService>();
        await service.StartAsync(captureMic, captureSystem);
        await Clients.Caller.SendAsync("RecordingStarted");
    }

    /// <summary>Called by the client to stop recording.</summary>
    public async Task StopRecording()
    {
        var service = Context.GetHttpContext()!.RequestServices.GetRequiredService<RecordingService>();
        await service.StopAsync();
        await Clients.Caller.SendAsync("RecordingStopped");
    }

    /// <summary>Called by the client to start playback.</summary>
    public async Task StartPlayback(long? startOffset, long? endOffset)
    {
        var service = Context.GetHttpContext()!.RequestServices.GetRequiredService<RecordingService>();
        service.StartPlayback(startOffset, endOffset);
        await Clients.Caller.SendAsync("PlaybackStarted");
    }

    /// <summary>Called by the client to stop playback.</summary>
    public async Task StopPlayback()
    {
        var service = Context.GetHttpContext()!.RequestServices.GetRequiredService<RecordingService>();
        service.StopPlayback();
        await Clients.Caller.SendAsync("PlaybackStopped");
    }

    /// <summary>Called by the client when text is edited in the browser.</summary>
    public async Task UpdateLineText(ulong lineId, string newText)
    {
        var service = Context.GetHttpContext()!.RequestServices.GetRequiredService<RecordingService>();
        service.UpdateLineText(lineId, newText);
        await Task.CompletedTask;
    }

    /// <summary>Called by the client to save the document.</summary>
    public async Task SaveDocument(string path)
    {
        var service = Context.GetHttpContext()!.RequestServices.GetRequiredService<RecordingService>();
        service.SaveDocument(path);
        await Clients.Caller.SendAsync("DocumentSaved");
    }

    /// <summary>Called by the client to load a document.</summary>
    public async Task LoadDocument(string path)
    {
        var service = Context.GetHttpContext()!.RequestServices.GetRequiredService<RecordingService>();
        service.LoadDocument(path);
        await Clients.Caller.SendAsync("DocumentLoaded");
    }

    /// <summary>Called by the client to get available audio devices.</summary>
    public async Task GetAudioDevices()
    {
        var service = Context.GetHttpContext()!.RequestServices.GetRequiredService<RecordingService>();
        var devices = service.GetMicDevices();
        await Clients.Caller.SendAsync("AudioDevices", devices);
    }
}
