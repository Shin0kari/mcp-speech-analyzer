using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace SpeechAnalyzer.Core;

internal static class ModelPromptJson
{
    internal static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.Cyrillic)
    };
}
