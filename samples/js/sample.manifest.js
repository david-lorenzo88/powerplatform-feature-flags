{
  "schema": 1,
  "module": { "key": "sample", "name": "Sample", "solution": "PdwFeatureFlagsSample" },
  "features": [
    {
      "key": "sample.order-form",
      "name": "Order form",
      "default": { "enabled": false, "version": 1 },
      "versions": [ { "number": 1 }, { "number": 2 } ],
      "requires": [],
      "components": [
        { "type": "view", "id": "b1f00001-0f1a-4c5e-9a00-000000000001", "name": "Orders of version 2", "minVersion": 2 }
      ]
    }
  ]
}
