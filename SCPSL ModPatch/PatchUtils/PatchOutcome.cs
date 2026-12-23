namespace SCPSL_ModPatch.PatchUtils
{
    internal sealed record PatchOutcome(string Name, string Status, string Message,
        int? PatchMethodIndex = null, string Source = "configured");
}
