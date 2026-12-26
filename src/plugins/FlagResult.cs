using System.Runtime.Serialization;

namespace Pdw.FeatureFlags.Plugins
{
    [DataContract]
    public sealed class FlagResult
    {
        [DataMember(Name = "key", Order = 0)] public string Key { get; set; }
        [DataMember(Name = "isEnabled", Order = 1)] public bool IsEnabled { get; set; }
        /// <summary>Always 0 when the feature is off.</summary>
        [DataMember(Name = "activeVersion", Order = 2)] public int ActiveVersion { get; set; }
        [DataMember(Name = "reason", Order = 3)] public string Reason { get; set; }

        public static FlagResult Off(string key, string reason) =>
            new FlagResult { Key = key, Reason = reason };
    }
}
