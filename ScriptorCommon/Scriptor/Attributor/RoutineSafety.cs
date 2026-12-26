using System.Text.Json.Serialization;

namespace Scripts.Scriptor.Attributor
{
    /// <summary>
    /// Says what running a routine can do. The GUI asks before running a destructive routine, and the MCP server
    /// passes the value on to AI clients as tool annotations.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<RoutineSafety>))]
    public enum RoutineSafety
    {
        /// <summary>Not declared. AI clients should assume the routine can change things.</summary>
        Unspecified = 0,

        /// <summary>Only looks at things; changes nothing.</summary>
        ReadOnly = 1,

        /// <summary>Changes things, but nothing is lost that can't be recreated.</summary>
        Normal = 2,

        /// <summary>Can erase or overwrite data, or can't be undone.</summary>
        Destructive = 3,
    }
}
