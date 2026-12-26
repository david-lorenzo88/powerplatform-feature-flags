using System.IO.Compression;
using System.Xml.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.PowerPlatform.Dataverse.Client;

/// <summary>Read-only: prints the published grid open command of the sample table.</summary>
static class RibbonCheck
{
    public static void Run(ServiceClient c)
    {
        var r = (RetrieveEntityRibbonResponse)c.Execute(new RetrieveEntityRibbonRequest
        { EntityName = "pdw_sampleorder", RibbonLocationFilter = RibbonLocationFilters.All });
        using var zip = new ZipArchive(new MemoryStream(r.CompressedEntityXml));
        using var stream = zip.GetEntry("RibbonXml.xml")!.Open();
        var doc = XDocument.Load(stream);
        foreach (var e in doc.Descendants("CommandDefinition").Where(e => (string)e.Attribute("Id") == "Mscrm.OpenRecordItem")) Console.WriteLine(e);
        foreach (var e in doc.Descendants("Button").Where(e => (string)e.Attribute("Command") == "Mscrm.OpenRecordItem"))
            Console.WriteLine($"button {(string)e.Attribute("Id")} in {(string)e.Parent!.Parent!.Attribute("Id")}");
    }
}
