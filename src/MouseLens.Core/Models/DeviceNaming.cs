namespace MouseLens.Core.Models;

public static class DeviceNaming
{
    /// <summary>
    /// Brand + model without repeating the brand: HID product strings and some database entries
    /// already start with it ("Rapoo" + "Rapoo Gaming Device", "ATK" + "ATK F1 / X1 Series").
    /// A composite brand such as "Compx / VGN" counts as repeated if the model starts with any part,
    /// and words the brand ends with are merged ("ASUS ROG" + "ROG Harpe" → "ASUS ROG Harpe").
    /// </summary>
    public static string Compose(string? brand, string? model)
    {
        brand = brand?.Trim() ?? "";
        model = model?.Trim() ?? "";
        if (model.Length == 0) return brand;
        if (brand.Length == 0) return model;

        foreach (string part in brand.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (StartsWithWord(model, part)) return model;
        }

        // Longest run of words that ends the brand and starts the model.
        string[] words = brand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int k = words.Length - 1; k >= 1; k--)
        {
            string tail = string.Join(' ', words[^k..]);
            if (StartsWithWord(model, tail)) return $"{string.Join(' ', words[..^k])} {model}";
        }
        return $"{brand} {model}";
    }

    private static bool StartsWithWord(string text, string word) =>
        text.StartsWith(word, StringComparison.OrdinalIgnoreCase)
        && (text.Length == word.Length || !char.IsLetterOrDigit(text[word.Length]));
}
