using TagLib;
using TagLib.Id3v2;
using TagLib.Ogg;
using File = TagLib.File;

namespace Core.Storage.Tags;

internal static class MusicBrainzRecordingIdTag
{
    private const string VorbisField = "MUSICBRAINZ_TRACKID";
    private const string Id3Owner = "http://musicbrainz.org";

    public static Guid? Read(File file)
    {
        string? value = (file.GetTag(TagTypes.Xiph) as XiphComment)?.GetFirstField(VorbisField);

        if(Guid.TryParse(value, out var id) && id != Guid.Empty)
        {
            return id;
        }

        var id3 = file.GetTag(TagTypes.Id3v2) as TagLib.Id3v2.Tag;
        value = id3 == null
            ? null
            : UniqueFileIdentifierFrame.Get(id3, Id3Owner, false)?.Identifier?.ToString(StringType.Latin1);
        return Guid.TryParse(value, out id) && id != Guid.Empty ? id : null;
    }

    public static void Write(File file, string value)
    {
        bool hasValue = value != "";

        if(file is TagLib.Flac.File || file is TagLib.Ogg.File)
        {
            var xiph = (XiphComment?)file.GetTag(TagTypes.Xiph, hasValue);
            xiph?.SetField(VorbisField, value);

            if(hasValue)
            {
                return;
            }
        }

        WriteId3(file, value, hasValue);
    }

    private static void WriteId3(File file, string value, bool hasValue)
    {
        var id3 = file.GetTag(TagTypes.Id3v2, hasValue) as TagLib.Id3v2.Tag;
        var frame = id3 == null ? null : UniqueFileIdentifierFrame.Get(id3, Id3Owner, hasValue);

        if(id3 == null || frame == null)
        {
            return;
        }

        if(hasValue)
        {
            frame.Identifier = ByteVector.FromString(value, StringType.Latin1);
        }
        else
        {
            id3.RemoveFrame(frame);
        }
    }
}
