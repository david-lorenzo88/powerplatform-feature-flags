using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

/// <summary>The Feature Flags admin app: views, forms, Sync commands, navigation and app access.</summary>
sealed partial class Deployer
{
    internal const string AdminApp = "pdw_FeatureFlags";
    const string LastChanged = "Last changed by sync";
    const string AdminScript = "pdw_/featureflags/admin.js";

    static Guid AppId(int kind, int number) => new($"b1f0000{kind}-0f1a-4c5e-9a01-{number:D12}");
    internal static readonly Guid EnabledView = AppId(1, 1), DisabledView = AppId(1, 2), NewerView = AppId(1, 3), PastRemovalView = AppId(1, 4), RetiredView = AppId(1, 5);
    static readonly Guid RequiresView = AppId(1, 6), RequiredByView = AppId(1, 7);
    static readonly Guid ModuleForm = AppId(2, 1), FeatureForm = AppId(2, 2), VersionForm = AppId(2, 3), DependencyForm = AppId(2, 4);

    void AdminAppStep()
    {
        // Unchanged manifests are skipped, so this is not the time of the last run.
        var column = Meta("pdw_module").Attributes.Single(a => a.LogicalName == "pdw_lastsyncedon");
        if (column.DisplayName.UserLocalizedLabel?.Label != LastChanged)
        {
            column.DisplayName = L(LastChanged);
            c.Execute(new UpdateAttributeRequest { EntityName = "pdw_module", Attribute = column, SolutionUniqueName = Core });
        }
        var views = Views();
        AdminForms(views);
        var app = AdminModule(views);
        SyncCommand("Sync all", "Sync every module's manifest", "main", 1, app);
        SyncCommand("Sync module", "Sync this module's manifest", "form", 0, app);
    }

    // ---- Views

    static string Fetch(string table, string columns, string body, string order, bool descending = false, bool distinct = false) =>
        $"<fetch version=\"1.0\" mapping=\"logical\"{(distinct ? " distinct=\"true\"" : "")}><entity name=\"{table}\"><attribute name=\"{table}id\" />" +
        string.Concat(columns.Split(' ').Where(x => !x.Contains('.')).Select(x => $"<attribute name=\"{x.Split(':')[0]}\" />")) +
        $"<order attribute=\"{order}\" descending=\"{(descending ? "true" : "false")}\" />{body}</entity></fetch>";

    // Columns are written as name:width; linked columns as alias.name:width.
    string Layout(string table, string columns) =>
        $"<grid name=\"resultset\" object=\"{Meta(table).ObjectTypeCode}\" jump=\"pdw_name\" select=\"1\" icon=\"1\" preview=\"1\"><row name=\"result\" id=\"{table}id\">" +
        string.Concat(columns.Split(' ').Select(x => x.Split(':')).Select(x => $"<cell name=\"{x[0]}\" width=\"{x[1]}\" />")) + "</row></grid>";

    static string When(string attribute, string op, string value = null) =>
        $"<condition attribute=\"{attribute}\" operator=\"{op}\"{(value == null ? "" : $" value=\"{value}\"")} />";

    Guid NewView(Guid id, string table, string name, string columns, string body, string order, bool distinct = false, string solution = Core)
    {
        var row = new Entity("savedquery", id)
        {
            ["name"] = name, ["fetchxml"] = Fetch(table, columns, body, order, false, distinct), ["layoutxml"] = Layout(table, columns)
        };
        if (Find("savedquery", "savedqueryid", id) != null) { c.Update(row); return id; }
        row["returnedtypecode"] = table;
        row["querytype"] = 0;
        c.Execute(new CreateRequest { Target = row, ["SolutionUniqueName"] = solution });
        return id;
    }

    // Views that Dataverse created with the table: 0 default public view, 4 quick find, 64 lookup.
    Guid StandardView(string table, int type, string name, string columns, string body, string order, bool descending = false)
    {
        var q = new QueryExpression("savedquery");
        q.Criteria.AddCondition("returnedtypecode", ConditionOperator.Equal, table);
        q.Criteria.AddCondition("querytype", ConditionOperator.Equal, type);
        q.Criteria.AddCondition("isdefault", ConditionOperator.Equal, true);
        var id = c.RetrieveMultiple(q).Entities.Single().Id;
        c.Update(new Entity("savedquery", id)
        {
            ["returnedtypecode"] = table, // unchanged, but quick find updates fail without it
            ["name"] = name, ["fetchxml"] = Fetch(table, columns, body, order, descending), ["layoutxml"] = Layout(table, columns)
        });
        return id;
    }

    sealed record ViewIds(Guid Modules, Guid Features, Guid Versions, Guid Dependencies, Guid[] All);

    ViewIds Views()
    {
        const string moduleLink = "<link-entity name=\"pdw_module\" from=\"pdw_moduleid\" to=\"pdw_moduleid\" link-type=\"inner\" alias=\"module\"><attribute name=\"pdw_isenabled\" />{0}</link-entity>";
        const string cols = "pdw_name:260 pdw_isenabled:90 pdw_activeversionid:200 pdw_moduleid:160 pdw_lifecycle:130 pdw_plannedremovaldate:150 pdw_key:220";
        const string find = "<filter type=\"and\"><condition attribute=\"statecode\" operator=\"eq\" value=\"0\" /></filter><filter type=\"or\" isquickfindfields=\"1\"><condition attribute=\"pdw_name\" operator=\"like\" value=\"{0}\" /><condition attribute=\"pdw_key\" operator=\"like\" value=\"{0}\" /></filter>";
        const string moduleCols = "pdw_name:260 pdw_isenabled:90 pdw_key:180 pdw_solutionname:220 pdw_lastsyncedon:170";
        const string versionCols = "pdw_name:240 pdw_number:90 pdw_isavailable:100 pdw_description:420";
        string Filter(string conditions, string type = "and") => $"<filter type=\"{type}\">{conditions}</filter>";

        var modules = StandardView("pdw_module", 0, "All Modules", moduleCols, "", "pdw_name");
        var moduleFind = StandardView("pdw_module", 4, "Quick Find Modules", moduleCols, find, "pdw_name");
        var features = StandardView("pdw_feature", 0, "All Features", cols, "", "pdw_name");
        var featureFind = StandardView("pdw_feature", 4, "Quick Find Features", cols, find, "pdw_name");
        var versions = StandardView("pdw_featureversion", 0, "All Versions", versionCols, "", "pdw_number", true);
        var versionLookup = StandardView("pdw_featureversion", 64, "Feature Version Lookup View", "pdw_name:240 pdw_description:420", "", "pdw_number", true);
        var dependencies = StandardView("pdw_featuredependency", 0, "All Dependencies", "pdw_featureid:240 pdw_requiredfeatureid:240 pdw_minimumversion:130", "", "pdw_name");

        NewView(EnabledView, "pdw_feature", "Enabled Features", cols, Filter(When("pdw_isenabled", "eq", "1")) + string.Format(moduleLink, Filter(When("pdw_isenabled", "eq", "1"))), "pdw_name");
        // A feature is also off when its module is off, so show both columns.
        NewView(DisabledView, "pdw_feature", "Disabled Features", cols.Replace("pdw_isenabled:90", "pdw_isenabled:90 module.pdw_isenabled:130"),
            Filter(When("pdw_isenabled", "eq", "0") + "<condition entityname=\"module\" attribute=\"pdw_isenabled\" operator=\"eq\" value=\"0\" />", "or") + string.Format(moduleLink, ""), "pdw_name");
        NewView(NewerView, "pdw_feature", "Newer Version Available", cols,
            "<link-entity name=\"pdw_featureversion\" from=\"pdw_featureversionid\" to=\"pdw_activeversionid\" link-type=\"inner\" alias=\"active\" />" +
            "<link-entity name=\"pdw_featureversion\" from=\"pdw_featureid\" to=\"pdw_featureid\" link-type=\"inner\" alias=\"newer\"><filter>" +
            When("pdw_isavailable", "eq", "1") + "</filter></link-entity>" +
            "<filter><condition entityname=\"newer\" attribute=\"pdw_number\" operator=\"gt\" valueof=\"active.pdw_number\" /></filter>", "pdw_name", true);
        NewView(PastRemovalView, "pdw_feature", "Past Removal Date", cols, Filter(When("pdw_plannedremovaldate", "olderthan-x-days", "1")), "pdw_plannedremovaldate");
        NewView(RetiredView, "pdw_feature", "Retired but Still Present", cols, Filter(When("pdw_lifecycle", "eq", "721000002")), "pdw_name");

        string Other(string column) => $"<link-entity name=\"pdw_feature\" from=\"pdw_featureid\" to=\"{column}\" link-type=\"outer\" alias=\"other\"><attribute name=\"pdw_isenabled\" /><attribute name=\"pdw_activeversionid\" /></link-entity>";
        NewView(RequiresView, "pdw_featuredependency", "Requires", "pdw_requiredfeatureid:240 pdw_minimumversion:130 other.pdw_isenabled:110 other.pdw_activeversionid:200", Other("pdw_requiredfeatureid"), "pdw_name");
        NewView(RequiredByView, "pdw_featuredependency", "Required By", "pdw_featureid:240 pdw_minimumversion:130 other.pdw_isenabled:110 other.pdw_activeversionid:200", Other("pdw_featureid"), "pdw_name");

        return new(modules, features, versions, dependencies, new[] { modules, moduleFind, features, featureFind, versions, versionLookup, dependencies,
            EnabledView, DisabledView, NewerView, PastRemovalView, RetiredView, RequiresView, RequiredByView });
    }

    // ---- Forms

    string FormLabels(string text) => $"<labels><label description=\"{text}\" languagecode=\"{_lcid}\" /></labels>";
    static string NewId() => Guid.NewGuid().ToString("B");

    string Field(string name, string label, string kind, bool editable = false)
    {
        var (type, parameters, span) = kind switch
        {
            "text" => ("4273EDBD-AC1D-40d3-9FB2-095C621B552D", "", ""),
            "memo" => ("E0DECE4B-6FC8-4a8f-A065-082708572369", "", " rowspan=\"3\""),
            "whole" => ("C6D124CA-7EDA-4a60-AEA9-7FB8D318B68F", "", ""),
            "date" => ("5B773807-9FB2-42db-97C3-7A91EFF8ADFF", "", ""),
            "choice" => ("3EF39988-22BB-4f0b-BBBE-64B5A3748AEE", "", ""),
            "bool" => ("67FAC785-CD58-4F9F-ABB3-4B7DDC6ED5ED", "", ""),
            "lookup" => ("270BD3DB-D9AF-4782-9025-509E298DEC0A", "<parameters><IsInlineNewEnabled>false</IsInlineNewEnabled></parameters>", ""),
            _ => throw new ArgumentException(kind)
        };
        return $"<row><cell id=\"{NewId()}\"{span}>{FormLabels(label)}<control id=\"{name}\" classid=\"{{{type}}}\" datafieldname=\"{name}\" disabled=\"{(editable ? "false" : "true")}\">{parameters}</control></cell></row>" +
            (span == "" ? "" : "<row /><row />");
    }

    string SubGrid(string id, string label, string table, string relationship, Guid view) =>
        $"<row><cell id=\"{NewId()}\" showlabel=\"true\" rowspan=\"6\">{FormLabels(label)}<control id=\"{id}\" classid=\"{{E7A81278-8635-4d9e-8D4D-59480B391C5B}}\" indicationOfSubgrid=\"true\">" +
        $"<parameters><ViewId>{view:B}</ViewId><IsUserView>false</IsUserView><RelationshipName>{relationship}</RelationshipName><TargetEntityType>{table}</TargetEntityType>" +
        "<AutoExpand>Fixed</AutoExpand><EnableQuickFind>false</EnableQuickFind><EnableViewPicker>false</EnableViewPicker><EnableJumpBar>false</EnableJumpBar><ChartGridMode>Grid</ChartGridMode>" +
        "<EnableChartPicker>false</EnableChartPicker><RecordsPerPage>8</RecordsPerPage></parameters></control></cell></row>" + string.Concat(Enumerable.Repeat("<row />", 5));

    string Section(string name, string label, params string[] rows) =>
        $"<section name=\"{name}\" id=\"{NewId()}\" showlabel=\"{(rows[0].Contains("indicationOfSubgrid") ? "false" : "true")}\" showbar=\"false\" columns=\"1\">{FormLabels(label)}<rows>{string.Concat(rows)}</rows></section>";

    string Tab(params string[] columns) =>
        $"<tab name=\"general\" id=\"{NewId()}\" expanded=\"true\" showlabel=\"true\">{FormLabels("General")}<columns>" +
        string.Concat(columns.Select(x => $"<column width=\"{100 / columns.Length}%\"><sections>{x}</sections></column>")) + "</columns></tab>";

    void AdminForm(Guid id, string table, string name, string tab, string onLoad = null)
    {
        var script = onLoad == null ? "" :
            $"<events><event name=\"onload\" application=\"false\" active=\"false\"><Handlers><Handler functionName=\"{onLoad}\" libraryName=\"{AdminScript}\" handlerUniqueId=\"{NewId()}\" enabled=\"true\" parameters=\"\" passExecutionContext=\"true\" /></Handlers></event></events>" +
            $"<formLibraries><Library name=\"{AdminScript}\" libraryUniqueId=\"{NewId()}\" /></formLibraries>";
        var row = new Entity("systemform", id)
        {
            ["name"] = name, ["formxml"] = $"<form><tabs>{tab}</tabs>{script}<DisplayConditions Order=\"0\" FallbackForm=\"true\"><Everyone /></DisplayConditions></form>"
        };
        if (Find("systemform", "formid", id) != null) { c.Update(row); return; }
        row["type"] = new OptionSetValue(2);
        row["objecttypecode"] = table;
        row["formactivationstate"] = new OptionSetValue(1);
        c.Execute(new CreateRequest { Target = row, ["SolutionUniqueName"] = Core });
    }

    void AdminForms(ViewIds views)
    {
        AdminForm(ModuleForm, "pdw_module", "Module", Tab(
            Section("settings", "Settings in this environment", Field("pdw_isenabled", "Enabled", "bool", true)) +
            Section("manifest", "From the manifest", Field("pdw_name", "Name", "text"), Field("pdw_key", "Key", "text"),
                Field("pdw_solutionname", "Solution", "text"), Field("pdw_lastsyncedon", LastChanged, "date")),
            Section("features_section", "Features", SubGrid("features", "Features", "pdw_feature", "pdw_feature_pdw_moduleid", views.Features))),
            "pdw.FlagAdmin.onModuleLoad");
        AdminForm(FeatureForm, "pdw_feature", "Feature", Tab(
            Section("settings", "Settings in this environment", Field("pdw_isenabled", "Enabled", "bool", true), Field("pdw_activeversionid", "Active version", "lookup", true)) +
            Section("manifest", "From the manifest", Field("pdw_name", "Name", "text"), Field("pdw_key", "Key", "text"), Field("pdw_moduleid", "Module", "lookup"),
                Field("pdw_description", "Description", "memo"), Field("pdw_ownername", "Owner", "text"), Field("pdw_lifecycle", "Lifecycle", "choice"),
                Field("pdw_plannedremovaldate", "Planned removal date", "date"), Field("pdw_defaultenabled", "Default enabled", "bool"), Field("pdw_defaultversion", "Default version", "whole")) +
            Section("components_section", "Flows and views that follow this flag", Field("pdw_componentstatus", "Last check", "memo")),
            Section("versions_section", "Versions", SubGrid("versions", "Versions", "pdw_featureversion", "pdw_featureversion_pdw_featureid", views.Versions)) +
            Section("requires_section", "Requires", SubGrid("requires", "Requires", "pdw_featuredependency", "pdw_featuredependency_pdw_featureid", RequiresView)) +
            Section("requiredby_section", "Required by", SubGrid("requiredby", "Required by", "pdw_featuredependency", "pdw_featuredependency_pdw_requiredfeatureid", RequiredByView))),
            "pdw.FlagAdmin.onFeatureLoad");
        AdminForm(VersionForm, "pdw_featureversion", "Feature Version", Tab(Section("manifest", "From the manifest", Field("pdw_name", "Name", "text"),
            Field("pdw_featureid", "Feature", "lookup"), Field("pdw_number", "Number", "whole"), Field("pdw_isavailable", "Available", "bool"), Field("pdw_description", "Description", "memo"))));
        AdminForm(DependencyForm, "pdw_featuredependency", "Feature Dependency", Tab(Section("manifest", "From the manifest", Field("pdw_name", "Name", "text"),
            Field("pdw_featureid", "Feature", "lookup"), Field("pdw_requiredfeatureid", "Required feature", "lookup"), Field("pdw_minimumversion", "Minimum version", "whole"))));
    }

    // ---- App

    Guid AdminModule(ViewIds views)
    {
        string Title(string t) => $"<Titles><Title LCID=\"{_lcid}\" Title=\"{t}\" /></Titles>";
        string SubArea(string table) => $"<SubArea Id=\"{table}_admin\" Entity=\"{table}\" Client=\"All,Outlook,OutlookLaptopClient,OutlookWorkstationClient,Web\" AvailableOffline=\"true\" PassParams=\"false\" Sku=\"All,OnPremise,Live,SPLA\" />";
        var map = Upsert(new Entity("sitemap")
        {
            ["sitemapname"] = "Feature Flags", ["sitemapnameunique"] = AdminApp,
            ["sitemapxml"] = $"<SiteMap><Area Id=\"pdw_admin_area\" ShowGroups=\"true\">{Title("Feature Flags")}<Group Id=\"pdw_admin_group\">{Title("Feature Flags")}{SubArea("pdw_feature")}{SubArea("pdw_module")}</Group></Area></SiteMap>"
        }, "sitemapnameunique", Core);
        var app = CreateOnce(new Entity("appmodule")
        {
            ["name"] = "Feature Flags", ["uniquename"] = AdminApp, ["clienttype"] = 4,
            ["description"] = "Turn features on or off and choose their version in this environment.",
            ["webresourceid"] = new Guid("953b9fac-1e5e-e611-80d6-00155ded156f")
        }, "uniquename", Core);

        var components = new EntityReferenceCollection { new("sitemap", map) };
        foreach (var table in FlagTables) components.Add(new("entity", Meta(table).MetadataId!.Value));
        foreach (var form in new[] { ModuleForm, FeatureForm, VersionForm, DependencyForm }) components.Add(new("systemform", form));
        foreach (var view in views.All) components.Add(new("savedquery", view));
        c.Execute(new AddAppComponentsRequest { AppId = app, Components = components });

        // Users see the app only through an associated role.
        var q = new QueryExpression("role");
        q.AddLink("appmoduleroles", "roleid", "roleid").LinkCriteria.AddCondition("appmoduleid", ConditionOperator.Equal, app);
        var have = c.RetrieveMultiple(q).Entities.Select(e => e.Id).ToHashSet();
        var roles = new[] { AdminRole, ReaderRole }.Select(n => FindRole(c, n)!.Value).Where(id => !have.Contains(id)).Select(id => new EntityReference("role", id)).ToList();
        if (roles.Count > 0) c.Associate("appmodule", app, new Relationship("appmoduleroles_association"), new EntityReferenceCollection(roles));
        return app;
    }

    // Modern commands: unlike the classic ribbon, they need no solution import and no ribbon rebuild.
    void SyncCommand(string label, string tip, string suffix, int location, Guid app) => Upsert(new Entity("appaction")
    {
        ["uniquename"] = $"pdw_SyncFeatureManifests!pdw_module!{suffix}", ["name"] = $"pdw_SyncFeatureManifests.{suffix}",
        ["buttonlabeltext"] = label, ["buttontooltiptitle"] = label, ["buttontooltipdescription"] = tip, ["buttonaccessibilitytext"] = label,
        ["fonticon"] = "$clientsvg:Refresh", ["type"] = new OptionSetValue(0), ["origin"] = new OptionSetValue(0),
        ["location"] = new OptionSetValue(location), ["sequence"] = 1m, ["hidden"] = false, ["isdisabled"] = false,
        ["context"] = new OptionSetValue(1), ["contextvalue"] = "pdw_module", ["contextentity"] = new EntityReference("entity", Meta("pdw_module").MetadataId!.Value),
        ["appmoduleid"] = new EntityReference("appmodule", app), ["visibilitytype"] = new OptionSetValue(0),
        ["onclickeventtype"] = new OptionSetValue(2), ["onclickeventjavascriptfunctionname"] = "pdw.FlagAdmin.sync",
        ["onclickeventjavascriptwebresourceid"] = Find("webresource", "name", AdminScript)!.ToEntityReference(),
        ["onclickeventjavascriptparameters"] = "[{\"type\":5,\"value\":null}]" // the grid or form
    }, "uniquename", Core);
}
