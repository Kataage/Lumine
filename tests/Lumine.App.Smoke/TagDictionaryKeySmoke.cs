using Lumine.Core.Tags;

internal static class TagDictionaryKeySmoke
{
    internal static void Run()
    {
        int cases = 0;
        void Require(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException("Tag dictionary #841: " + detail);
            cases++;
        }
        void Key(string input, TagDictionaryTermKind kind, string expected)
        {
            Require(TagDictionaryKey.TryCreate(input, kind, out var key) && key == expected,
                "unexpected lookup key");
        }
        void Invalid(string? input, TagDictionaryTermKind kind)
        {
            Require(!TagDictionaryKey.TryCreate(input, kind, out var key) &&
                key.Length == 0, "invalid lookup key accepted");
        }

        var name = TagDictionaryTermKind.Canonical;
        var alias = TagDictionaryTermKind.Alias;
        var jp = TagDictionaryTermKind.JapaneseLabel;
        Key(" White Shirt ", name, "white_shirt");
        Key("white_shirt", name, "white_shirt");
        Key("RUCKSACK", alias, "rucksack");
        Key("white__shirt", name, "white__shirt");
        Key("blue  sky", name, "blue__sky");
        Key("tag_(example)", name, "tag_(example)");
        Key("100%_\"quoted\"", name, "100%_\"quoted\"");
        Key("NOT", name, "not");
        Key("Cafe\u0301", name, "café");
        Key("Ａ", name, "ａ"); // NFC does not conflate compatibility spellings.
        Key("ｶﾀｶﾅ", jp, "カタカナ");
        Key("色 見本", jp, "色 見本");
        Key("色_見本", jp, "色_見本");
        Key("ＡＢＣ", jp, "abc");
        Key("笑い", jp, "笑い");
        Key("笑い", jp, "笑い"); // Equal keys do not imply equal source tags.
        Key(new string('a', TagDictionaryKey.MaxNameLength), name,
            new string('a', TagDictionaryKey.MaxNameLength));
        Key(new string('色', TagDictionaryKey.MaxLabelLength), jp,
            new string('色', TagDictionaryKey.MaxLabelLength));

        Invalid(null, name);
        Invalid("   ", jp);
        Invalid("a\0b", name);
        Invalid("a\tb", alias);
        Invalid("a\nb", jp);
        Invalid("a\u2028b", jp);
        Invalid("a\u3000b", name);
        Invalid("\uD800", jp);
        Invalid("\uDC00", name);
        Invalid(new string('x', TagDictionaryKey.MaxNameLength + 1), name);
        Invalid(new string('色', TagDictionaryKey.MaxLabelLength + 1), jp);
        Invalid("test", (TagDictionaryTermKind)999);
        Console.WriteLine($"[tag-841-key-contract] PASS cases={cases}; lookup keys only, no user tag mutation");
    }
}
