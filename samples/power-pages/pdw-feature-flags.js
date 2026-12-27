// Power Pages server logic "pdw-feature-flags". Called from Liquid; see README.md.
// Everything resolves to "off" on failure, so new content never appears by accident.

function check() {
    var off = { isEnabled: false, activeVersion: 0, reason: "Error" };
    // Depending on the operation, answers arrive as text or as an object.
    function parse(value) {
        return typeof value === "string" ? JSON.parse(value) : value;
    }
    try {
        var key = String(JSON.parse(Server.Context.Input || "{}").feature || "").trim().toLowerCase();
        // Only names that a manifest could contain reach Dataverse.
        if (!/^[a-z0-9]+(-[a-z0-9]+)*\.[a-z0-9]+(-[a-z0-9]+)*$/.test(key)) {
            off.reason = "NotFound";
            return JSON.stringify(off);
        }
        var response = parse(Server.Connector.Dataverse.InvokeCustomApi("post", "pdw_GetFeature", JSON.stringify({ FeatureKey: key })));
        if (!response || !response.IsSuccessStatusCode) {
            Server.Logger.Error("pdw_GetFeature failed for " + key + ": " + (response ? response.StatusCode + " " + response.ReasonPhrase : "no answer"));
            return JSON.stringify(off);
        }
        var body = parse(response.Body);
        return JSON.stringify({
            isEnabled: body.IsEnabled === true,
            activeVersion: body.IsEnabled === true ? body.ActiveVersion : 0,
            reason: body.Reason
        });
    } catch (error) {
        Server.Logger.Error("Feature flag not read: " + error);
        return JSON.stringify(off);
    }
}
