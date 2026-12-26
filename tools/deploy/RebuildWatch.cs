using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Query;

/// <summary>Read-only: waits for the latest environment-wide command bar rebuild to finish.</summary>
static class RebuildWatch
{
    public static int Run(ServiceClient c)
    {
        var stop = DateTime.UtcNow.AddMinutes(45);
        while (DateTime.UtcNow < stop)
        {
            var q = new QueryExpression("msdyn_solutionhistory")
            { ColumnSet = new("msdyn_name", "msdyn_starttime", "msdyn_endtime", "msdyn_result"), TopCount = 1 };
            q.Criteria.AddCondition("msdyn_name", ConditionOperator.Equal, "RibbonMetadataGeneration");
            q.AddOrder("msdyn_starttime", OrderType.Descending);
            var row = c.RetrieveMultiple(q).Entities.FirstOrDefault();
            if (row == null) { Console.WriteLine("No rebuild found"); return 1; }
            if (row.Contains("msdyn_endtime"))
            {
                Console.WriteLine($"Rebuild started {row["msdyn_starttime"]:u}, ended {row["msdyn_endtime"]:u}, succeeded: {(row.Contains("msdyn_result") ? row["msdyn_result"] : "unknown")}");
                return 0;
            }
            Thread.Sleep(TimeSpan.FromSeconds(30));
        }
        Console.WriteLine("Still running after 45 minutes");
        return 1;
    }
}
