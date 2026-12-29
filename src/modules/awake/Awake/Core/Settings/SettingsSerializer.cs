// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.Json;
using Microsoft.PowerToys.Settings.UI.Library;

namespace Awake.Core.Settings
{
    /// <summary>
    /// Reads and writes the JSON of the Awake settings file.
    /// </summary>
    internal static class SettingsSerializer
    {
        /// <summary>
        /// Parses the content of a settings file, as SettingsUtils does.
        /// </summary>
        /// <returns>false when the content is not a valid Awake settings document.</returns>
        internal static bool TryDeserialize(byte[] content, [NotNullWhen(true)] out AwakeSettings? settings)
        {
            using StreamReader reader = new(new MemoryStream(content));

            // Null characters can be left around the text by a damaged file system.
            string text = reader.ReadToEnd().Trim('\0');

            try
            {
                settings = JsonSerializer.Deserialize(text, SettingsSerializationContext.Default.AwakeSettings);
            }
            catch (JsonException)
            {
                settings = null;
            }

            // Settings without properties are of no use to anybody.
            if (settings?.Properties == null)
            {
                settings = null;
            }

            return settings != null;
        }

        /// <summary>
        /// Produces the content of a settings file.
        /// </summary>
        internal static byte[] Serialize(AwakeSettings settings)
        {
            return JsonSerializer.SerializeToUtf8Bytes(settings);
        }
    }
}
