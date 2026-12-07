namespace Huishoudboek.Web;

internal static class CategoryIcons
{
    private static readonly (string Icon, string Label)[] Choices =
    [
        ("", "NoCategoryIcon"),
        ("tag", "Category"),
        ("house", "CategoryIconHome"),
        ("cart", "CategoryIconGroceries"),
        ("car", "CategoryIconTransport"),
        ("energy", "CategoryIconEnergy"),
        ("utensils", "CategoryIconDining"),
        ("shop", "CategoryIconShopping"),
        ("heart", "CategoryIconHealth"),
        ("gift", "CategoryIconGifts"),
        ("calendar", "ContractsTitle"),
        ("wallet", "Income"),
        ("savings", "SavingsPurpose"),
        ("transfer", "OwnAccountPurpose")
    ];

    public static IEnumerable<FieldOption> Options() => Choices.Select(choice => new FieldOption(choice.Icon, UiCulture.Text(choice.Label)));

    public static bool Contains(string? icon) => !string.IsNullOrEmpty(icon) && Choices.Any(choice => choice.Icon == icon);
}
