using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Scripts.Scriptor.Attributor
{
    public class ScriptRoutineAttribute : Attribute
    {
        public string Name { get; private set; } = null;
        public string Description { get; private set; } = null;

        /// <summary>What running the routine can do, for example <c>Safety = RoutineSafety.Destructive</c>.</summary>
        public RoutineSafety Safety { get; set; } = RoutineSafety.Unspecified;

        public ScriptRoutineAttribute(string displayName, string displayDescription)
        {
            Name = displayName;
            Description = displayDescription;
        }

        public ScriptRoutineAttribute()
        {

        }
    }
}
