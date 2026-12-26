using System;

namespace Scripts.Scriptor.Attributor
{
    /// <summary>Lists the collection under a heading in the sidebar, together with others of the same group.</summary>
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class ScriptCollectionGroupAttribute : Attribute
    {
        public ScriptCollectionGroupAttribute(string name)
        {
            Name = name;
        }

        public string Name { get; }
    }
}
