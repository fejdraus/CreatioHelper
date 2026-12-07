using System.Text.Json.Serialization;

namespace CreatioHelper.Infrastructure.Services.Sync;

[JsonSerializable(typeof(SyncthingGlobalAnnouncement))]
internal partial class GlobalAnnouncementJson : JsonSerializerContext
{
}
