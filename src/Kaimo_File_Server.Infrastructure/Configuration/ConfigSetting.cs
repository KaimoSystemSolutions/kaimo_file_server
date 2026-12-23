using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text;

namespace Kaimo_File_Server.Infrastructure.Configuration
{
    public class ConfigSetting
    {
        public string Key { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// The value in effect before the current change, for the audit log: the default when there was
        /// no row yet, and with the defaults of fields the stored JSON did not have yet. Null if unknown.
        /// </summary>
        [NotMapped]
        public string? Previous { get; set; }
    }
}
