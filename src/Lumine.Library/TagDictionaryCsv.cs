using System.Text;

namespace Lumine.Library;

// Headerless five-column tagdb-updater CSV. A quoted comma or escaped
// double quote is literal. Embedded newlines are not valid dictionary keys.
// Do not use ReadLine (unbounded) or split a quoted CSV on commas.
internal static class TagDictionaryCsv
{
    internal const int MaxRecordChars = 65536;

    internal static string[]? ReadRow(TextReader reader, CancellationToken token)
    {
        var fields = new List<string>(5);
        var field = new StringBuilder();
        bool quoted = false, closed = false, started = false;
        int chars = 0;
        void Add()
        {
            if (fields.Count == 5) throw new InvalidDataException("Too many CSV fields.");
            fields.Add(field.ToString());
            field.Clear();
            closed = false;
        }
        while (true)
        {
            if ((chars & 255) == 0) token.ThrowIfCancellationRequested();
            int value = reader.Read();
            if (value < 0)
            {
                if (quoted) throw new InvalidDataException("Unclosed CSV quote.");
                if (!started) return null;
                Add();
                break;
            }
            started = true;
            if (++chars > MaxRecordChars) throw new InvalidDataException("CSV record budget.");
            char c = (char)value;
            if (quoted)
            {
                if (c is '\r' or '\n') throw new InvalidDataException("Multiline CSV value.");
                if (c == '"')
                {
                    if (reader.Peek() == '"')
                    {
                        reader.Read();
                        if (++chars > MaxRecordChars) throw new InvalidDataException("CSV record budget.");
                        field.Append('"');
                    }
                    else { quoted = false; closed = true; }
                }
                else field.Append(c);
            }
            else if (c == ',') Add();
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && reader.Peek() == '\n') reader.Read();
                Add();
                break;
            }
            else if (closed) throw new InvalidDataException("Unexpected text after CSV quote.");
            else if (c == '"')
            {
                if (field.Length != 0) throw new InvalidDataException("Unexpected CSV quote.");
                quoted = true;
            }
            else field.Append(c);
        }
        if (fields.Count != 5) throw new InvalidDataException("Expected five CSV fields.");
        return fields.ToArray();
    }
}
