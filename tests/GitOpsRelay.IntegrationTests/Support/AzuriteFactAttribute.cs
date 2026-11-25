namespace GitOpsRelay.IntegrationTests;

internal sealed class AzuriteFactAttribute : FactAttribute
{
    public AzuriteFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("GITOPSRELAY_TEST_AZURITE") != "1")
            Skip = "Start local Azurite and set GITOPSRELAY_TEST_AZURITE=1.";
    }
}
