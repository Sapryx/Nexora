using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Core.Storage.Tags;
using Core.Tracks;
using Core.Tracks.Identification;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nexora.ViewModels;
using Tests.Shared.Storage;

namespace Nexora.UiTests.Views;

public sealed class TrackEditorTests : IDisposable
{
    private readonly string directory = TestMainWindow.CreateTemporaryDirectory();

    [AvaloniaFact]
    public void FetchMetadata_FillsEditorAndWritesOnlyOnSave()
    {
        using var app = new TestMainWindow();
        var lookup = Mock.Get(app.Services.GetRequiredService<IMusicBrainzTrackLookup>());
        var editor = app.Services.GetRequiredService<TrackEditorVm>();
        string path = TestWavFile.Create(directory);
        var track = new AudioTrack(path, new Metadata() { Title = "Local Title", Artists = ["Local Artist"] });
        var id = Guid.NewGuid();
        lookup.Setup(it => it.FetchAsync(path, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MusicBrainzRecording()
            {
                Id = id,
                Title = "Fetched Title",
                Artists = ["First Artist", "Second Artist"]
            });

        editor.Open(track, null);
        Dispatcher.UIThread.RunJobs();
        app.Click(app.Find<Button>("FetchMetadataButton"));

        Assert.Equal("Fetched Title", app.Find<TextBox>("TitleBox").Text);
        Assert.Equal(id.ToString(), app.Find<TextBox>("RecordingIdBox").Text);
        Assert.Equal(["First Artist", "Second Artist"], editor.EditedArtists);
        Assert.Null(new TagLibMetadataLoader().Load(path).MusicBrainzRecordingId);
        Assert.Null(track.Metadata.MusicBrainzRecordingId);

        app.Click(app.Find<Button>("SaveButton"));
        app.WaitUntil(() => !editor.IsOpen);

        var saved = new TagLibMetadataLoader().Load(path);
        Assert.Equal("Fetched Title", saved.Title);
        Assert.Equal(["First Artist", "Second Artist"], saved.Artists);
        Assert.Equal(id, saved.MusicBrainzRecordingId);
    }

    public void Dispose()
    {
        Directory.Delete(directory, true);
    }
}
