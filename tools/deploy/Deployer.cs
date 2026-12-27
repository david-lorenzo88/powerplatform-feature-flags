using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

/// <summary>Creates the prototype in an unmanaged state. Safe to run again: existing items are reused.</summary>
sealed partial class Deployer(ServiceClient c, string root, string startAt = null)
{
    const string Core = "PdwFeatureFlags", Sample = "PdwFeatureFlagsSample", Order = "pdw_sampleorder";
    const string LibName = "pdw_/featureflags/featureflags.js", SampleName = "pdw_/featureflags/samples/sampleorder.js";
    static readonly Guid[] Forms = Enumerable.Range(0, 3).Select(i => new Guid($"b1f00000-0f1a-4c5e-9a00-00000000000{i}")).ToArray();
    int _lcid;

    public void Run()
    {
        _lcid = (int)c.RetrieveMultiple(new QueryExpression("organization") { ColumnSet = new("languagecode") }).Entities[0]["languagecode"];
        Step("Publisher and solutions", Solutions);
        Step("Tables", Tables);
        Step("Auditing", Auditing);
        Step("Plugins and Custom APIs", Apis);
        Step("Security roles", Roles);
        Step("Web resources", WebResources);
        Step("Forms", CreateForms);
        Step("Sample view", SampleView);
        Step("Grid open command", Ribbon);
        Step("Flow", Flow);
        Step("Plugin step state", EnsureStepActive);
        Step("App", App);
        Step("Sample page", SamplePage);
        Step("Admin app", AdminAppStep);
        Step("Publish", Publish);
        Step("Flag data", Data);
        Step("App address", AppUrl);
        if (!_started) throw new ArgumentException("Unknown step " + startAt);
    }

    bool _started = startAt == null;

    void Step(string name, Action action)
    {
        var only = startAt?.StartsWith("only:") == true;
        var match = only ? startAt[5..].Split(',').Contains(name, StringComparer.OrdinalIgnoreCase) : string.Equals(name, startAt, StringComparison.OrdinalIgnoreCase);
        _started |= match;
        if (!_started || (only && !match)) return;
        var w = System.Diagnostics.Stopwatch.StartNew();
        Console.WriteLine($"> {name}");
        action();
        Console.WriteLine($"  done in {w.Elapsed.TotalSeconds:0}s");
    }

    Entity Find(string table, string column, object value, params string[] columns)
    {
        var q = new QueryExpression(table) { ColumnSet = new(columns), TopCount = 1 };
        q.Criteria.AddCondition(column, ConditionOperator.Equal, value);
        // These tables hide unpublished rows from normal queries.
        if (table is "appmodule" or "sitemap" or "systemform" or "webresource")
        {
            var draft = (RetrieveUnpublishedMultipleResponse)c.Execute(new RetrieveUnpublishedMultipleRequest { Query = q });
            if (draft.EntityCollection.Entities.Count > 0) return draft.EntityCollection.Entities[0];
        }
        return c.RetrieveMultiple(q).Entities.FirstOrDefault();
    }

    Guid Upsert(Entity e, string key, string solution = null)
    {
        var existing = Find(e.LogicalName, key, e[key]);
        if (existing != null)
        {
            e.Id = existing.Id;
            c.Update(e);
            return e.Id;
        }
        var request = new CreateRequest { Target = e };
        if (solution != null) request["SolutionUniqueName"] = solution;
        return ((CreateResponse)c.Execute(request)).id;
    }

    Guid CreateOnce(Entity e, string key, string solution) =>
        Find(e.LogicalName, key, e[key])?.Id ?? Upsert(e, key, solution);

    void Solutions()
    {
        var publisher = Find("publisher", "customizationprefix", "pdw")?.Id ?? c.Create(new Entity("publisher")
        {
            ["uniquename"] = "pdw", ["friendlyname"] = "Prodware",
            ["customizationprefix"] = "pdw", ["customizationoptionvalueprefix"] = 72100
        });
        foreach (var (name, label) in new[] { (Core, "PDW Feature Flags"), (Sample, "PDW Feature Flags Sample") })
            if (Find("solution", "uniquename", name) == null)
                c.Create(new Entity("solution")
                {
                    ["uniquename"] = name, ["friendlyname"] = label, ["version"] = "0.1.0.0",
                    ["publisherid"] = new EntityReference("publisher", publisher)
                });
    }

    Label L(string text) => new(text, _lcid);

    bool TableExists(string name)
    {
        var q = new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Entity };
        _tables ??= ((RetrieveAllEntitiesResponse)c.Execute(q)).EntityMetadata.Select(e => e.LogicalName).ToHashSet();
        return _tables.Contains(name);
    }
    HashSet<string> _tables;

    EntityMetadata Meta(string table) => ((RetrieveEntityResponse)c.Execute(new RetrieveEntityRequest
    { LogicalName = table, EntityFilters = EntityFilters.All, RetrieveAsIfPublished = true })).EntityMetadata;

    void Table(string solution, string name, string label, string plural, params AttributeMetadata[] columns)
    {
        if (!TableExists(name))
            c.Execute(new CreateEntityRequest
            {
                SolutionUniqueName = solution,
                Entity = new EntityMetadata
                {
                    SchemaName = name, DisplayName = L(label), DisplayCollectionName = L(plural),
                    OwnershipType = OwnershipTypes.OrganizationOwned, IsActivity = false
                },
                PrimaryAttribute = new StringAttributeMetadata
                {
                    SchemaName = "pdw_name", DisplayName = L("Name"), MaxLength = 200,
                    RequiredLevel = new(AttributeRequiredLevel.ApplicationRequired), FormatName = StringFormatName.Text
                }
            });
        var have = Meta(name).Attributes.Select(a => a.LogicalName).ToHashSet();
        foreach (var column in columns.Where(a => !have.Contains(a.SchemaName)))
            c.Execute(new CreateAttributeRequest { EntityName = name, Attribute = column, SolutionUniqueName = solution });
    }

    StringAttributeMetadata Text(string name, string label) =>
        new() { SchemaName = name, DisplayName = L(label), MaxLength = 200, FormatName = StringFormatName.Text };

    MemoAttributeMetadata Memo(string name, string label) => new() { SchemaName = name, DisplayName = L(label), MaxLength = 2000 };

    IntegerAttributeMetadata Whole(string name, string label) => new() { SchemaName = name, DisplayName = L(label), MinValue = 1, MaxValue = 10000 };

    BooleanAttributeMetadata Bool(string name, string label, bool value) => new()
    {
        SchemaName = name, DisplayName = L(label), DefaultValue = value,
        OptionSet = new BooleanOptionSetMetadata(new OptionMetadata(L("On"), 1), new OptionMetadata(L("Off"), 0))
    };

    void Lookup(string child, string column, string label, string parent, CascadeType onDelete, string solution = Core)
    {
        var meta = Meta(child);
        if (meta.Attributes.Any(a => a.LogicalName == column)) return;
        c.Execute(new CreateOneToManyRequest
        {
            SolutionUniqueName = solution,
            Lookup = new LookupAttributeMetadata { SchemaName = column, DisplayName = L(label) },
            OneToManyRelationship = new OneToManyRelationshipMetadata
            {
                SchemaName = $"{child}_{column}", ReferencedEntity = parent, ReferencingEntity = child,
                CascadeConfiguration = new CascadeConfiguration
                {
                    Assign = CascadeType.NoCascade, Share = CascadeType.NoCascade, Unshare = CascadeType.NoCascade,
                    Reparent = CascadeType.NoCascade, Merge = CascadeType.NoCascade, Delete = onDelete
                }
            }
        });
    }

    void Key(string table, string name, params string[] columns)
    {
        if (Meta(table).Keys.Any(k => k.LogicalName == name)) return;
        c.Execute(new CreateEntityKeyRequest
        {
            EntityName = table, SolutionUniqueName = Core,
            EntityKey = new EntityKeyMetadata { SchemaName = name, DisplayName = L("Key"), KeyAttributes = columns }
        });
    }

    void Tables()
    {
        Table(Core, "pdw_module", "Module", "Modules", Text("pdw_key", "Key"), Bool("pdw_isenabled", "Enabled", true),
            Text("pdw_solutionname", "Solution"), Text("pdw_manifesthash", "Manifest hash"),
            Text("pdw_environmentid", "Environment of the flags"),
            new DateTimeAttributeMetadata { SchemaName = "pdw_componentsrequestedon", DisplayName = L("Component check requested on"), Format = DateTimeFormat.DateAndTime },
            new DateTimeAttributeMetadata { SchemaName = "pdw_lastsyncedon", DisplayName = L(LastChanged), Format = DateTimeFormat.DateAndTime });
        Table(Core, "pdw_feature", "Feature", "Features", Text("pdw_key", "Key"), Bool("pdw_isenabled", "Enabled", false),
            Memo("pdw_description", "Description"), Text("pdw_ownername", "Owner"),
            new MemoAttributeMetadata { SchemaName = "pdw_components", DisplayName = L("Component list"), MaxLength = 100000 }, Memo("pdw_componentstatus", "Components"),
            Bool("pdw_defaultenabled", "Default enabled", false), Whole("pdw_defaultversion", "Default version"),
            new DateTimeAttributeMetadata
            {
                SchemaName = "pdw_plannedremovaldate", DisplayName = L("Planned removal date"),
                Format = DateTimeFormat.DateOnly, DateTimeBehavior = DateTimeBehavior.DateOnly
            },
            new PicklistAttributeMetadata
            {
                SchemaName = "pdw_lifecycle", DisplayName = L("Lifecycle"),
                OptionSet = new OptionSetMetadata(new OptionMetadataCollection(new[]
                {
                    new OptionMetadata(L("In development"), 721000000), new OptionMetadata(L("Released"), 721000001), new OptionMetadata(L("Retired"), 721000002)
                })) { IsGlobal = false, OptionSetType = OptionSetType.Picklist }
            });
        Table(Core, "pdw_featureversion", "Feature Version", "Feature Versions",
            Whole("pdw_number", "Number"), Memo("pdw_description", "Description"), Bool("pdw_isavailable", "Available", true));
        Table(Core, "pdw_featuredependency", "Feature Dependency", "Feature Dependencies", Whole("pdw_minimumversion", "Minimum version"));
        Table(Sample, Order, "Sample Order", "Sample Orders", Text("pdw_processedby", "Processed by"));
        Lookup("pdw_feature", "pdw_moduleid", "Module", "pdw_module", CascadeType.Restrict);
        Lookup("pdw_featureversion", "pdw_featureid", "Feature", "pdw_feature", CascadeType.Restrict);
        Lookup("pdw_feature", "pdw_activeversionid", "Active version", "pdw_featureversion", CascadeType.RemoveLink);
        Lookup("pdw_featuredependency", "pdw_featureid", "Feature", "pdw_feature", CascadeType.Restrict);
        Lookup("pdw_featuredependency", "pdw_requiredfeatureid", "Required feature", "pdw_feature", CascadeType.Restrict);
        // Gives the sample a subgrid and an associated grid, to open rows by version from there too.
        Lookup(Order, "pdw_parentorderid", "Parent order", Order, CascadeType.RemoveLink, Sample);
        Key("pdw_featuredependency", "pdw_featuredependencykey", "pdw_featureid", "pdw_requiredfeatureid");
        Key("pdw_module", "pdw_modulekey", "pdw_key");
        Key("pdw_feature", "pdw_featurekey", "pdw_key");
        Key("pdw_featureversion", "pdw_featureversionkey", "pdw_featureid", "pdw_number");
    }

    Guid Assembly(string path, string solution)
    {
        var name = AssemblyName.GetAssemblyName(path);
        return Upsert(new Entity("pluginassembly")
        {
            ["name"] = name.Name, ["version"] = name.Version!.ToString(), ["culture"] = "neutral",
            ["publickeytoken"] = Convert.ToHexString(name.GetPublicKeyToken()!).ToLowerInvariant(),
            ["content"] = Convert.ToBase64String(File.ReadAllBytes(path)),
            ["isolationmode"] = new OptionSetValue(2), ["sourcetype"] = new OptionSetValue(0)
        }, "name", solution);
    }

    Guid PluginType(Guid assembly, string type) => CreateOnce(new Entity("plugintype")
    {
        ["typename"] = type, ["name"] = type, ["friendlyname"] = type,
        ["pluginassemblyid"] = new EntityReference("pluginassembly", assembly)
    }, "typename", null);

    void Api(string name, string label, bool workflow, Guid type, string input, params (string Name, int Type)[] outputs) =>
        Api(name, label, workflow, type, input, false, null, outputs);

    Guid Api(string name, string label, bool workflow, Guid type, string input, bool optional, string privilege, params (string Name, int Type)[] outputs)
    {
        var api = CreateOnce(new Entity("customapi")
        {
            ["executeprivilegename"] = privilege,
            ["uniquename"] = name, ["name"] = label, ["displayname"] = label, ["description"] = label,
            ["bindingtype"] = new OptionSetValue(0), ["isfunction"] = false, ["isprivate"] = false,
            ["allowedcustomprocessingsteptype"] = new OptionSetValue(0), ["workflowsdkstepenabled"] = workflow,
            ["plugintypeid"] = new EntityReference("plugintype", type)
        }, "uniquename", Core);
        ApiPart(api, name, "customapirequestparameter", input, 10, optional);
        foreach (var o in outputs) ApiPart(api, name, "customapiresponseproperty", o.Name, o.Type);
        return api;
    }

    void ApiPart(Guid api, string apiName, string table, string param, int kind, bool optional = false)
    {
        var q = new QueryExpression(table);
        q.Criteria.AddCondition("customapiid", ConditionOperator.Equal, api);
        q.Criteria.AddCondition("uniquename", ConditionOperator.Equal, param);
        if (c.RetrieveMultiple(q).Entities.Count > 0) return;
        var e = new Entity(table)
        {
            ["uniquename"] = param, ["name"] = $"{apiName}.{param}", ["displayname"] = param, ["description"] = param,
            ["type"] = new OptionSetValue(kind), ["customapiid"] = new EntityReference("customapi", api)
        };
        if (table == "customapirequestparameter") e["isoptional"] = optional;
        c.Execute(new CreateRequest { Target = e, ["SolutionUniqueName"] = Core });
    }

    void Apis()
    {
        var core = Assembly(Path.Combine(root, "src/plugins/bin/Debug/net462/Pdw.FeatureFlags.Plugins.dll"), Core);
        Api("pdw_GetFeature", "Get Feature", true, PluginType(core, "Pdw.FeatureFlags.Plugins.GetFeaturePlugin"),
            "FeatureKey", ("IsEnabled", 0), ("ActiveVersion", 7), ("Reason", 10));
        Api("pdw_GetFeatures", "Get Features", false, PluginType(core, "Pdw.FeatureFlags.Plugins.GetFeaturesPlugin"),
            "ModuleKey", ("FeaturesJson", 10));
        // Only users who may change flags can run the sync.
        var sync = Api("pdw_SyncFeatureManifests", "Sync Feature Manifests", false, PluginType(core, "Pdw.FeatureFlags.Plugins.SyncFeatureManifestsPlugin"),
            "ModuleKey", true, "prvWritepdw_feature", ("Succeeded", 0), ("ResultJson", 10));
        ApiPart(sync, "pdw_SyncFeatureManifests", "customapirequestparameter", "ConfirmEnvironment", 0, optional: true);

        var sample = Assembly(Path.Combine(root, "samples/plugins/bin/Debug/net462/Pdw.FeatureFlags.Sample.dll"), Sample);
        PreOperation("PDW sample: stamp order", PluginType(sample, "Pdw.FeatureFlags.Sample.StampOrderPlugin"), "Create", Order, Sample);

        var rules = PluginType(core, "Pdw.FeatureFlags.Plugins.FlagRulesPlugin");
        foreach (var table in FlagTables)
            foreach (var message in new[] { "Create", "Update" })
                PreOperation($"PDW rules: {message} of {table}", rules, message, table, Core);

        // Asynchronous: turning a flow on can be slow or fail, and neither may affect the flag change.
        var components = PluginType(core, "Pdw.FeatureFlags.Plugins.ComponentSwitchPlugin");
        RegisterStep("PDW components: change of pdw_feature", components, "Update", "pdw_feature", Core, 40, true, "pdw_isenabled,pdw_activeversionid");
        RegisterStep("PDW components: change of pdw_module", components, "Update", "pdw_module", Core, 40, true, "pdw_isenabled,pdw_componentsrequestedon");
    }

    static readonly string[] FlagTables = { "pdw_module", "pdw_feature", "pdw_featureversion", "pdw_featuredependency" };

    void PreOperation(string name, Guid type, string messageName, string table, string solution) => RegisterStep(name, type, messageName, table, solution, 20, false, null);

    void RegisterStep(string name, Guid type, string messageName, string table, string solution, int stage, bool async, string columns)
    {
        var message = Find("sdkmessage", "name", messageName)!.Id;
        var fq = new QueryExpression("sdkmessagefilter");
        fq.Criteria.AddCondition("sdkmessageid", ConditionOperator.Equal, message);
        fq.Criteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, table);
        CreateOnce(new Entity("sdkmessageprocessingstep")
        {
            ["name"] = name, ["stage"] = new OptionSetValue(stage), ["mode"] = new OptionSetValue(async ? 1 : 0),
            ["asyncautodelete"] = async, ["filteringattributes"] = columns,
            ["rank"] = 1, ["supporteddeployment"] = new OptionSetValue(0),
            ["eventhandler"] = new EntityReference("plugintype", type),
            ["sdkmessageid"] = new EntityReference("sdkmessage", message),
            ["sdkmessagefilterid"] = c.RetrieveMultiple(fq).Entities.Single().ToEntityReference()
        }, "name", solution);
    }

    internal const string AdminRole = "Feature Flags Administrator", ReaderRole = "Feature Flags Reader";
    // Applies to every audited record the user can read, so only administrators get it.
    internal const string AuditHistoryPrivilege = "prvReadRecordAuditHistory";

    /// <summary>Everything each role grants, at organization level. No create or delete: rows come from the sync, which runs as SYSTEM.</summary>
    internal static readonly Dictionary<string, string[]> RolePrivileges = new()
    {
        [ReaderRole] = FlagTables.Select(t => "prvRead" + t).ToArray(),
        [AdminRole] = FlagTables.Select(t => "prvRead" + t)
            .Concat(new[] { "prvWritepdw_module", "prvWritepdw_feature", "prvAppendpdw_feature", "prvAppendTopdw_featureversion", AuditHistoryPrivilege }).ToArray()
    };

    // Dataverse keeps these on every role, Basic User included, even after they are replaced.
    internal static readonly string[] PlatformPrivileges = { "prvReadSharePointDocument", "prvReadSharePointData", "prvWriteSharePointData", "prvCreateSharePointData" };

    internal static Guid? FindRole(ServiceClient c, string name)
    {
        var q = new QueryExpression("role");
        q.Criteria.AddCondition("name", ConditionOperator.Equal, name);
        q.AddLink("businessunit", "businessunitid", "businessunitid").LinkCriteria.AddCondition("parentbusinessunitid", ConditionOperator.Null);
        return c.RetrieveMultiple(q).Entities.FirstOrDefault()?.Id;
    }

    // Both roles are additions to a normal user role such as Basic User.
    void Roles()
    {
        var bq = new QueryExpression("businessunit");
        bq.Criteria.AddCondition("parentbusinessunitid", ConditionOperator.Null);
        var root = c.RetrieveMultiple(bq).Entities.Single().ToEntityReference();
        foreach (var role in RolePrivileges) Role(role.Key, root, role.Value);
    }

    void Role(string name, EntityReference unit, string[] privileges)
    {
        var id = FindRole(c, name) ?? ((CreateResponse)c.Execute(new CreateRequest
        {
            Target = new Entity("role") { ["name"] = name, ["businessunitid"] = unit },
            ["SolutionUniqueName"] = Core
        })).id;
        var q = new QueryExpression("privilege") { ColumnSet = new("name") };
        q.Criteria.AddCondition("name", ConditionOperator.In, privileges.Cast<object>().ToArray());
        var found = c.RetrieveMultiple(q).Entities;
        if (found.Count != privileges.Length) throw new InvalidOperationException($"Found {found.Count} of {privileges.Length} privileges for {name}.");
        // Replace, not add: Dataverse gives every new role some defaults, such as reading plug-in assemblies.
        c.Execute(new ReplacePrivilegesRoleRequest
        {
            RoleId = id,
            Privileges = found.Select(e => new RolePrivilege { PrivilegeId = e.Id, Depth = PrivilegeDepth.Global }).ToArray()
        });
    }

    void WebResources()
    {
        void Script(string name, string file, string solution) => Upsert(new Entity("webresource")
        {
            ["name"] = name, ["displayname"] = name, ["webresourcetype"] = new OptionSetValue(3),
            ["content"] = Convert.ToBase64String(File.ReadAllBytes(Path.Combine(root, file)))
        }, "name", solution);
        Script(LibName, "src/sdk-js/featureflags.js", Core);
        Script(AdminScript, "src/sdk-js/admin.js", Core);
        Script(SampleName, "samples/js/sampleorder.js", Sample);
        Script("pdw_/featureflags/sample.manifest.js", "samples/js/sample.manifest.js", Sample);
        PublishXml($"<webresources>{string.Concat(new[] { LibName, AdminScript, SampleName }.Select(n => $"<webresource>{Find("webresource", "name", n)!.Id:B}</webresource>"))}</webresources>");
    }

    string FormXml(string title, Guid orders)
    {
        string Labels(string t) => $"<labels><label description=\"{t}\" languagecode=\"{_lcid}\" /></labels>";
        string Row(string field, string label) =>
            $"<row><cell id=\"{Guid.NewGuid():B}\">{Labels(label)}<control id=\"{field}\" classid=\"{{4273EDBD-AC1D-40d3-9FB2-095C621B552D}}\" datafieldname=\"{field}\" /></cell></row>";
        string Library(string name) => $"<Library name=\"{name}\" libraryUniqueId=\"{Guid.NewGuid():B}\" />";
        return $"<form><tabs><tab name=\"general\" id=\"{Guid.NewGuid():B}\" expanded=\"true\" showlabel=\"true\">{Labels(title)}" +
            $"<columns><column width=\"100%\"><sections><section name=\"main\" id=\"{Guid.NewGuid():B}\" showlabel=\"true\" showbar=\"false\" columns=\"1\">{Labels(title)}" +
            $"<rows>{Row("pdw_name", "Name")}{Row("pdw_processedby", "Processed by")}{Field("pdw_parentorderid", "Parent order", "lookup", true)}{SubGrid("child_orders", "Child orders", Order, $"{Order}_pdw_parentorderid", orders)}</rows></section></sections></column></columns></tab></tabs>" +
            $"<events><event name=\"onload\" application=\"false\" active=\"false\"><Handlers><Handler functionName=\"PdwSample.onLoad\" libraryName=\"{SampleName}\" " +
            $"handlerUniqueId=\"{Guid.NewGuid():B}\" enabled=\"true\" parameters=\"\" passExecutionContext=\"true\" /></Handlers></event></events>" +
            $"<formLibraries>{Library(LibName)}{Library(SampleName)}</formLibraries>" +
            "<DisplayConditions Order=\"0\" FallbackForm=\"true\"><Everyone /></DisplayConditions></form>";
    }

    void CreateForms()
    {
        var titles = new[] { "Order (flag off)", "Order v1", "Order v2" };
        var view = new QueryExpression("savedquery");
        view.Criteria.AddCondition("returnedtypecode", ConditionOperator.Equal, Order);
        view.Criteria.AddCondition("querytype", ConditionOperator.Equal, 0);
        view.Criteria.AddCondition("isdefault", ConditionOperator.Equal, true);
        var orders = c.RetrieveMultiple(view).Entities.Single().Id;
        for (var i = 0; i < 3; i++)
            if (Find("systemform", "formid", Forms[i]) != null)
                c.Update(new Entity("systemform", Forms[i]) { ["formxml"] = FormXml(titles[i], orders) });
            else
                c.Execute(new CreateRequest
                {
                    Target = new Entity("systemform", Forms[i])
                    {
                        ["name"] = titles[i], ["type"] = new OptionSetValue(2), ["objecttypecode"] = Order,
                        ["formxml"] = FormXml(titles[i], orders), ["formactivationstate"] = new OptionSetValue(1)
                    },
                    ["SolutionUniqueName"] = Sample
                });
    }

    // The sample manifest assigns this view to version 2, so it is on only while that version is active.
    void SampleView() => NewView(new("b1f00001-0f1a-4c5e-9a00-000000000001"), Order, "Orders of version 2", "pdw_name:260 pdw_processedby:260",
        $"<filter type=\"and\">{When("pdw_processedby", "like", "v2%")}</filter>", "pdw_name", solution: Sample);

    // Ribbon XML can only be changed through a solution import.
    void Ribbon()
    {
        // The export contains published components only, and importing it back would discard newer unpublished ones, such as the forms.
        PublishXml($"<entities><entity>{Order}</entity></entities>");
        var zip = ((ExportSolutionResponse)c.Execute(new ExportSolutionRequest { SolutionName = Sample, Managed = false })).ExportSolutionFile;
        using var stream = new MemoryStream();
        stream.Write(zip);
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = archive.GetEntry("customizations.xml")!;
            XDocument doc;
            using (var reader = entry.Open()) doc = XDocument.Load(reader);
            var entity = doc.Descendants("Entity").Single(e => ((string)e.Element("Name")).Equals(Order, StringComparison.OrdinalIgnoreCase));
            var ribbon = XElement.Parse(RibbonXml());
            if (entity.Element("RibbonDiffXml") is { } old) old.ReplaceWith(ribbon); else entity.Add(ribbon);
            entry.Delete();
            using var writer = archive.CreateEntry("customizations.xml").Open();
            doc.Save(writer);
        }
        c.Execute(new ImportSolutionRequest { CustomizationFile = stream.ToArray(), OverwriteUnmanagedCustomizations = true, PublishWorkflows = true });
    }

    static string RibbonXml()
    {
        string Button(string grid) =>
            $"<CustomAction Id=\"pdw.{grid}.{Order}.Open.Action\" Location=\"Mscrm.{grid}.{Order}.MainTab.Management.Controls._children\" Sequence=\"5\">" +
            $"<CommandUIDefinition><Button Id=\"Mscrm.OpenRecordItem\" Command=\"Mscrm.OpenRecordItem\" LabelText=\"Open by version\" Alt=\"Open by version\" ToolTipTitle=\"Open by version\" ToolTipDescription=\"Open the form for the active feature version\" ModernImage=\"Edit\" TemplateAlias=\"o1\" Sequence=\"5\" /></CommandUIDefinition></CustomAction>";
        return "<RibbonDiffXml><CustomActions>" + Button("HomepageGrid") + Button("SubGrid") + "</CustomActions>" +
            "<Templates><RibbonTemplates Id=\"Mscrm.Templates\" /></Templates><CommandDefinitions><CommandDefinition Id=\"Mscrm.OpenRecordItem\">" +
            // Without a selection rule the command is hidden as soon as a row is selected.
            "<EnableRules><EnableRule Id=\"pdw.OneRowSelected\" /></EnableRules><DisplayRules /><Actions>" +
            // The first action only makes the shared library load before the sample script.
            $"<JavaScriptFunction FunctionName=\"isNaN\" Library=\"$webresource:{LibName}\" />" +
            $"<JavaScriptFunction FunctionName=\"PdwSample.openRecord\" Library=\"$webresource:{SampleName}\"><CrmParameter Value=\"SelectedControlSelectedItemReferences\" /></JavaScriptFunction>" +
            "</Actions></CommandDefinition></CommandDefinitions><RuleDefinitions><TabDisplayRules /><DisplayRules /><EnableRules><EnableRule Id=\"pdw.OneRowSelected\"><SelectionCountRule AppliesTo=\"SelectedEntity\" Minimum=\"1\" Maximum=\"1\" /></EnableRule></EnableRules></RuleDefinitions><LocLabels /></RibbonDiffXml>";
    }

    // Created off: a person has to choose the connection before a flow can be turned on.
    void Flow()
    {
        const string name = "PDW sample: run the active version", reference = "pdw_featureflagssample_dataverse";
        CreateOnce(new Entity("connectionreference")
        {
            ["connectionreferencelogicalname"] = reference, ["connectionreferencedisplayname"] = "PDW Feature Flags Sample Dataverse",
            ["connectorid"] = "/providers/Microsoft.PowerApps/apis/shared_commondataserviceforapps"
        }, "connectionreferencelogicalname", Sample);
        if (Find("workflow", "name", name) != null) { Console.WriteLine("  the flow already exists and was left as it is"); return; }
        c.Execute(new CreateRequest
        {
            Target = new Entity("workflow")
            {
                ["name"] = name, ["category"] = new OptionSetValue(5), ["type"] = new OptionSetValue(1), ["primaryentity"] = "none",
                ["description"] = "Checks sample.order-form first, then runs the actions of the active version.",
                ["clientdata"] = File.ReadAllText(Path.Combine(root, "samples/flows/check-flag.json"))
            },
            ["SolutionUniqueName"] = Sample
        });
    }

    // An import with PublishWorkflows = false leaves plug-in steps disabled.
    void EnsureStepActive()
    {
        var step = Find("sdkmessageprocessingstep", "name", "PDW sample: stamp order", "statecode")!;
        var state = step.GetAttributeValue<OptionSetValue>("statecode").Value;
        Console.WriteLine($"  step was {(state == 0 ? "enabled" : "disabled")}");
        if (state != 0)
            c.Update(new Entity(step.LogicalName, step.Id) { ["statecode"] = new OptionSetValue(0), ["statuscode"] = new OptionSetValue(1) });
    }

    void App()
    {
        if (Find("appmodule", "uniquename", "pdw_FeatureFlagsSample") != null) return;
        string SubArea(string table) => $"<SubArea Id=\"{table}_area\" Entity=\"{table}\" Client=\"All,Outlook,OutlookLaptopClient,OutlookWorkstationClient,Web\" AvailableOffline=\"true\" PassParams=\"false\" Sku=\"All,OnPremise,Live,SPLA\" />";
        string Title(string t) => $"<Titles><Title LCID=\"{_lcid}\" Title=\"{t}\" /></Titles>";
        var map = CreateOnce(new Entity("sitemap")
        {
            ["sitemapname"] = "PDW Feature Flags Sample", ["sitemapnameunique"] = "pdw_FeatureFlagsSample",
            ["sitemapxml"] = $"<SiteMap><Area Id=\"pdw_area\" ShowGroups=\"true\">{Title("Feature Flags")}" +
                $"<Group Id=\"pdw_group\">{Title("Prototype")}{string.Concat(new[] { Order, "pdw_feature", "pdw_module", "pdw_featureversion" }.Select(SubArea))}</Group></Area></SiteMap>"
        }, "sitemapnameunique", Sample);
        var app = CreateOnce(new Entity("appmodule")
        {
            ["name"] = "PDW Feature Flags Sample", ["uniquename"] = "pdw_FeatureFlagsSample", ["clienttype"] = 4,
            ["webresourceid"] = new Guid("953b9fac-1e5e-e611-80d6-00155ded156f")
        }, "uniquename", Sample);
        var components = new EntityReferenceCollection { new("sitemap", map) };
        foreach (var form in Forms) components.Add(new("systemform", form));
        c.Execute(new AddAppComponentsRequest { AppId = app, Components = components });
    }

    // Pages can only be created in Studio. An app can open a page only if it is registered as one of its elements.
    void SamplePage()
    {
        const string title = "PDW Sample Page";
        var page = Find("canvasapp", "displayname", title, "name");
        if (page == null) { Console.WriteLine($"  '{title}' is not here; see samples/pages/sample-page.md"); return; }
        var app = Find("appmodule", "uniquename", "pdw_FeatureFlagsSample")!.Id;
        var name = $"pdw_pdw_FeatureFlagsSample_canvasappid_{page["name"]}";
        CreateOnce(new Entity("appelement")
        {
            ["uniquename"] = name, ["name"] = name,
            ["parentappmoduleid"] = new EntityReference("appmodule", app), ["canvasappid"] = new EntityReference("canvasapp", page.Id)
        }, "uniquename", Sample);
        PublishXml($"<appmodules><appmodule>{app:D}</appmodule></appmodules>");
        Console.WriteLine($"  https://{c.ConnectedOrgUriActual.Host.Replace(".api.", ".")}/main.aspx?appid={app:D}&pagetype=custom&name={page["name"]}");
    }

    void Publish()
    {
        var apps = new[] { "pdw_FeatureFlagsSample", AdminApp };
        PublishXml("<entities><entity>pdw_module</entity><entity>pdw_feature</entity><entity>pdw_featureversion</entity><entity>pdw_featuredependency</entity>" +
            $"<entity>{Order}</entity></entities><appmodules>{string.Concat(apps.Select(a => $"<appmodule>{Find("appmodule", "uniquename", a)!.Id:D}</appmodule>"))}</appmodules>" +
            $"<sitemaps>{string.Concat(apps.Select(a => $"<sitemap>{Find("sitemap", "sitemapnameunique", a)!.Id:D}</sitemap>"))}</sitemaps>");
    }

    // Only this prototype's components, never PublishAll: the environment is shared.
    void AppUrl()
    {
        foreach (var (app, table) in new[] { (AdminApp, "pdw_feature"), ("pdw_FeatureFlagsSample", Order) })
            Console.WriteLine($"  {app}: https://{c.ConnectedOrgUriActual.Host.Replace(".api.", ".")}/main.aspx?appid={Find("appmodule", "uniquename", app)!.Id:D}&pagetype=entitylist&etn={table}");
    }

    void PublishXml(string inner) => PublishXml(c, inner);

    internal static void PublishXml(ServiceClient c, string inner) => c.Execute(new PublishXmlRequest { ParameterXml = $"<importexportxml>{inner}</importexportxml>" });

    void Data()
    {
        var result = c.Execute(new OrganizationRequest("pdw_SyncFeatureManifests")).Results;
        Console.WriteLine($"  {result["ResultJson"]}");
        if (!(bool)result["Succeeded"]) throw new InvalidOperationException("Manifest sync failed.");
        CreateOnce(new Entity(Order) { ["pdw_name"] = "Order A" }, "pdw_name", null);
        var parent = Find(Order, "pdw_name", "Order A")!.ToEntityReference();
        var child = CreateOnce(new Entity(Order) { ["pdw_name"] = "Order B" }, "pdw_name", null);
        c.Update(new Entity(Order, child) { ["pdw_parentorderid"] = parent });
    }
}
