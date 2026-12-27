// Feature flags for a Power Apps code app. Copy this file into the app; README.md shows how to connect it.
// Everything resolves to "off" on failure, so new behaviour never appears by accident.

export interface FeatureFlag {
  isEnabled: boolean;
  /** The active version, or 0 when the feature is off. */
  activeVersion: number;
  reason: string;
}

/** The part of the generated service's result that is used here. */
export interface ServiceResult {
  success: boolean;
  data?: unknown;
  error?: unknown;
}

/** Calls the generated service of pdw_GetFeature. */
export type GetFeature = (featureKey: string) => Promise<ServiceResult>;

const off = (reason: string): FeatureFlag => ({ isEnabled: false, activeVersion: 0, reason });

export function createFeatureFlags(getFeature: GetFeature, ttlMs = 5 * 60 * 1000, now: () => number = Date.now) {
  const cache = new Map<string, { expires: number; flag: Promise<FeatureFlag> }>();

  async function read(key: string): Promise<FeatureFlag> {
    try {
      const result = await getFeature(key);
      if (!result.success) throw result.error ?? new Error("pdw_GetFeature failed");
      const data = (result.data ?? {}) as { IsEnabled?: unknown; ActiveVersion?: unknown; Reason?: unknown };
      if (typeof data.IsEnabled !== "boolean") throw new Error("pdw_GetFeature returned an unexpected answer");
      const flag = { isEnabled: data.IsEnabled, activeVersion: Number(data.ActiveVersion ?? 0), reason: String(data.Reason ?? "") };
      if (flag.reason === "NotFound") console.warn(`[pdw] Feature '${key}' not found; treated as off.`);
      return flag;
    } catch (error) {
      console.warn(`[pdw] Feature '${key}' could not be read; treated as off.`, error);
      return off("Error");
    }
  }

  function get(featureKey: string): Promise<FeatureFlag> {
    const key = featureKey.trim().toLowerCase();
    const cached = cache.get(key);
    if (cached && cached.expires > now()) return cached.flag;
    const flag = read(key);
    cache.set(key, { expires: now() + ttlMs, flag });
    // A failure is not an answer: ask again next time.
    void flag.then((f) => { if (f.reason === "Error" && cache.get(key)?.flag === flag) cache.delete(key); });
    return flag;
  }

  return { get, isEnabled: async (featureKey: string) => (await get(featureKey)).isEnabled };
}
