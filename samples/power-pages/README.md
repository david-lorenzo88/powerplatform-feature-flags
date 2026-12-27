# Feature flags in Power Pages

The page asks for the flag while it is rendered on the server, so content of a feature that is off never reaches the browser.

**Not yet run on a site.** The script is tested with a simulated server. The calls follow the Microsoft documentation for [server logic](https://learn.microsoft.com/en-us/power-pages/configure/author-server-logic), [server objects](https://learn.microsoft.com/en-us/power-pages/configure/server-objects) and the [`serverlogic` tag](https://learn.microsoft.com/en-us/power-pages/configure/liquid/liquid-objects). Check these first:

- Whether visitors who are not signed in can call `pdw_GetFeature`. The documentation does not say which permissions `InvokeCustomApi` uses.
- Whether a variable assigned inside an included template can be read after the include. If not, put the lines of the template in the page itself.

## Set up

1. In the design studio, open **Set up > Server logic** and create `pdw-feature-flags` with the content of [pdw-feature-flags.js](pdw-feature-flags.js).
2. Add every web role whose users will see the pages. For public pages, include Anonymous Users.
3. Create the web template `PDW Feature` with [feature.liquid](feature.liquid).

## Use

```liquid
{% include 'PDW Feature' feature: 'sales.quote-approval' %}
{% if pdw_version >= 2 %}
  ...approval matrix...
{% elsif pdw_version == 1 %}
  ...single approver...
{% else %}
  ...what the page showed before...
{% endif %}
```

- Each check is a call during rendering. Check a feature once per page and reuse the variable.
- If the site caches the page or its header and footer, a change of the flag shows when that cache expires.
- Hiding content is not security. Forms and the site's Web API still work if table permissions allow them, so check the flag in the plug-in behind them too.
