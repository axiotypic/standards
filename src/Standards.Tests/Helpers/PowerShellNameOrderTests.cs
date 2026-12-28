namespace Standards.Tests.Helpers;

/// <summary>
/// The order PowerShell's <c>Sort-Object</c> gave names, which decides, among others, the order of
/// api-documents' hosts, the release notes' components, databases and packages, and the pending
/// release cuts. The expected orders are what PowerShell 7 printed for the same names.
/// </summary>
public sealed class PowerShellNameOrderTests
{
    [Fact]
    public void Punctuation_sorts_before_letters_underscore_before_hyphen_before_dot_ignoring_case() =>
        Assert.Equal(
            ["APP_x", "APP-x", "app.a", "APP.B", "APP.b.Api"],
            Sorted("APP.b.Api", "APP.B", "app.a", "APP_x", "APP-x"));

    [Fact]
    public void Uncaptured_app_ids_sort_as_the_script_wrote_them() =>
        // As the parity run of new-api-documents.ps1 wrote them.
        Assert.Equal(
            ["app-api-a", "app-api-a_b", "app-api-a-b", "app-api-ab", "app-staff-api-assets", "app-staff-api-b"],
            Sorted("app-staff-api-b", "app-api-ab", "app-api-a-b", "app-staff-api-assets", "app-api-a_b", "app-api-a"));

    [Fact]
    public void Digits_sort_before_letters_and_a_prefix_before_what_extends_it() =>
        Assert.Equal(
            ["Api", "Api2", "Api2x", "ApiA"],
            Sorted("ApiA", "Api2x", "Api", "Api2"));

    private static IEnumerable<string> Sorted(params string[] names) => names.Order(PowerShellNameOrder.Instance);

    [Fact]
    public void Names_that_differ_only_in_case_are_equal()
    {
        Assert.Equal(0, PowerShellNameOrder.Instance.Compare("APP.Fixture.Api", "app.fixture.api"));
        Assert.True(PowerShellNameOrder.Instance.Compare("a", "B") < 0);
        Assert.True(PowerShellNameOrder.Instance.Compare("B", "a") > 0);
    }

    [Fact]
    public void Null_sorts_first_and_other_characters_last_by_code()
    {
        Assert.True(PowerShellNameOrder.Instance.Compare(null, "a") < 0);
        Assert.True(PowerShellNameOrder.Instance.Compare("a", null) > 0);
        Assert.Equal(0, PowerShellNameOrder.Instance.Compare(null, null));
        Assert.True(PowerShellNameOrder.Instance.Compare("z", "é") < 0);
    }

    [Fact]
    public void Punctuation_comes_before_digits_and_letters_in_the_collations_order()
    {
        // As pwsh sorts the printable ASCII characters, but for the case of equal letters, which
        // Sort-Object treats as the same.
        var characters = Enumerable.Range(33, 94).Select(code => ((char)code).ToString()).Where(text => !char.IsUpper(text[0]));

        Assert.Equal("_-,;:!?.'\"()[]{}@*/\\&#%`^+<=>|~$0123456789abcdefghijklmnopqrstuvwxyz", string.Concat(characters.Order(PowerShellNameOrder.Instance)));
    }

    [Fact]
    public void Names_sort_as_PowerShell_sorted_them()
    {
        string[] names = ["state", "_common", "assets", "a-b", "ab", "a_b", "a.b", "a1", "a-c", "ac", "Core"];

        Assert.Equal(["_common", "a_b", "a-b", "a-c", "a.b", "a1", "ab", "ac", "assets", "Core", "state"], names.Order(PowerShellNameOrder.Instance));
    }

    [Fact]
    public void Case_is_ignored()
    {
        Assert.Equal(0, PowerShellNameOrder.Instance.Compare("Acme.Core.A", "acme.core.a"));
        Assert.True(PowerShellNameOrder.Instance.Compare("Acme.Core", "acme.core.a") < 0);
    }
}
