using System.Globalization;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class ProgramTests
{
    [Fact]
    public void InvalidProfilePathReportsStartupErrorInSystemLanguage()
    {
        const string variable = "RUSTTEXT_PROFILE_DIR";
        var oldProfile = Environment.GetEnvironmentVariable(variable);
        var oldCulture = CultureInfo.CurrentUICulture;
        var oldLanguage = Ui.Language;
        var oldError = Console.Error;
        using var error = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable(variable, "relative");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Ui.Initialize("ru");
            Console.SetError(error);

            Assert.Equal(1, Program.Main([]));
            Assert.Equal("RUSTTEXT_PROFILE_DIR must contain an absolute path.", error.ToString().TrimEnd());
        }
        finally
        {
            Console.SetError(oldError);
            Ui.Initialize(oldLanguage);
            CultureInfo.CurrentUICulture = oldCulture;
            Environment.SetEnvironmentVariable(variable, oldProfile);
        }
    }
}
