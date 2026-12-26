// pdw_/featureflags/samples/sampleorder.js
// Libraries load in parallel, whatever their order on the form, so this file must not
// use `pdw` until one of its functions is called.
window.PdwSample = (function () {
  "use strict";

  function router() {
    window.pdw.FormRouter.register("pdw_sampleorder", {
      feature: "sample.order-form",
      forms: {
        0: "b1f00000-0f1a-4c5e-9a00-000000000000",
        1: "b1f00000-0f1a-4c5e-9a00-000000000001",
        2: "b1f00000-0f1a-4c5e-9a00-000000000002"
      }
    });
    return window.pdw.FormRouter;
  }

  return {
    onLoad: (executionContext) => router().guard(executionContext),
    openRecord: (selectedItems) => router().open(selectedItems[0])
  };
})();
