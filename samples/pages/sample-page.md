# Sample custom page

`PDW Sample Page` is part of the `PdwFeatureFlagsSample` solution. Pages can only be created in Power Apps Studio, so `deploy` does not create it; it adds an existing page to the sample app.

To build it in a new environment:

1. In the sample solution, select **New > App > Page**.
2. Add two data sources: **Environment** and **Sample Orders**.
3. Set `OnVisible` of the screen:

   ```powerfx
   Set(OrderForm, Environment.pdw_GetFeature({FeatureKey: "sample.order-form"}))
   ```

4. Add a text control with this `Text`:

   ```powerfx
   Switch(Coalesce(OrderForm.ActiveVersion, 0), 0, "Feature off", 1, "Order page v1", "Order page v2") &
       " | enabled: " & OrderForm.IsEnabled &
       " | version: " & OrderForm.ActiveVersion &
       " | reason: " & OrderForm.Reason &
       " | orders: " & CountRows('Sample Orders')
   ```

5. Save it as `PDW Sample Page`, publish it, and run `deploy` with `"only:Sample page"`.

Two things to copy into your own pages:

- **Use `Coalesce(..., 0)`.** Until the flag is read, or if the call fails, the version is blank. Blank does not match `0`, so without `Coalesce` the page would show the newest version.
- **Connect at least one Dataverse table.** With `Environment` as its only data source, the published page got "This app is not authorized to access this resource". It worked after a table was added and the page and the app were published again.
