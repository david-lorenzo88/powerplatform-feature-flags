import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import vm from "node:vm";
import { createFeatureFlags } from "../../samples/code-apps/featureFlags.ts";

console.warn = () => {};
const answer = (IsEnabled, ActiveVersion, Reason) => ({ success: true, data: { IsEnabled, ActiveVersion, Reason } });

test("code app: reads once, then uses the cache until it expires", async () => {
  let calls = 0, time = 0;
  const flags = createFeatureFlags(async (key) => { calls++; assert.equal(key, "sales.a"); return answer(true, 2, "Enabled"); }, 1000, () => time);
  const [a, b] = await Promise.all([flags.get(" Sales.A "), flags.get("sales.a")]);
  assert.deepEqual(a, { isEnabled: true, activeVersion: 2, reason: "Enabled" });
  assert.deepEqual(b, a);
  assert.equal(calls, 1);
  time = 1001;
  assert.equal(await flags.isEnabled("sales.a"), true);
  assert.equal(calls, 2);
});

test("code app: every failure is off, and is asked again", async () => {
  const answers = [
    async () => { throw new Error("offline"); },
    async () => ({ success: false, error: new Error("403") }),
    async () => ({ success: true, data: null }),
    async () => answer(true, 1, "Enabled")
  ];
  const flags = createFeatureFlags(() => answers.shift()());
  for (let i = 0; i < 3; i++) assert.deepEqual(await flags.get("sales.a"), { isEnabled: false, activeVersion: 0, reason: "Error" });
  assert.equal((await flags.get("sales.a")).activeVersion, 1);
});

function serverLogic(input, invoke) {
  const env = { calls: [], errors: [] };
  const context = vm.createContext({ Server: {
    Context: { Input: input },
    Logger: { Error: (m) => env.errors.push(m) },
    Connector: { Dataverse: { InvokeCustomApi: (...a) => { env.calls.push(a); return invoke(...a); } } }
  } });
  const source = fs.readFileSync(new URL("../../samples/power-pages/pdw-feature-flags.js", import.meta.url), "utf8");
  env.source = source;
  vm.runInContext(source, context);
  env.result = JSON.parse(vm.runInContext("check()", context));
  return env;
}
const ok = (body) => ({ StatusCode: 200, IsSuccessStatusCode: true, ReasonPhrase: "OK", Body: JSON.stringify(body) });
const OFF = { isEnabled: false, activeVersion: 0, reason: "Error" };

test("Power Pages: returns the active version, whether the answer is text or an object", () => {
  for (const wrap of [JSON.stringify, (x) => x]) {
    const env = serverLogic('{"feature":"Sales.A"}', () => wrap(ok({ IsEnabled: true, ActiveVersion: 2, Reason: "Enabled" })));
    assert.deepEqual(env.result, { isEnabled: true, activeVersion: 2, reason: "Enabled" });
    assert.deepEqual(env.calls, [["post", "pdw_GetFeature", '{"FeatureKey":"sales.a"}']]);
  }
});

test("Power Pages: every failure is off and is logged", () => {
  const cases = [() => { throw new Error("x"); }, () => null, () => ({ StatusCode: 403, IsSuccessStatusCode: false, ReasonPhrase: "Forbidden" }), () => "not json"];
  for (const invoke of cases) {
    const env = serverLogic('{"feature":"sales.a"}', invoke);
    assert.deepEqual(env.result, OFF);
    assert.equal(env.errors.length, 1);
  }
});

test("Power Pages: a name that no manifest can contain is not sent to Dataverse", () => {
  for (const input of ["", '{"feature":"x"}', '{"feature":"sales.a\' or 1"}']) {
    const env = serverLogic(input, () => assert.fail());
    assert.equal(env.result.isEnabled, false);
    assert.equal(env.calls.length, 0);
  }
});

test("Power Pages: avoids the words that server logic rejects", () => {
  const { source } = serverLogic('{"feature":"sales.a"}', () => null);
  for (const word of ["eval(", "Function(", "setTimeout(", "require(", "fs.", "child_process", "__proto__", "prototype", "debugger", "fetch", "XMLHttpRequest"])
    assert.ok(!source.includes(word), word);
});
