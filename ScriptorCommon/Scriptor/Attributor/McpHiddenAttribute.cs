using System;

namespace Scripts.Scriptor.Attributor
{
    /// <summary>Keeps a routine, or every routine in a collection, out of the MCP server.</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public sealed class McpHiddenAttribute : Attribute
    {
    }
}
