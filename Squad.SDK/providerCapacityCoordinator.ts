export type ProviderCapacityRoute = {
    provider?: {
        baseUrl?: string;
        type?: string;
    } | null;
    profileId?: string;
    model?: string;
};

export type ProviderCapacityPermit = {
    key: string;
    generation: number;
    probe: boolean;
};

type Deferred = {
    promise: Promise<void>;
    resolve: () => void;
};

type ProviderCapacityLane = {
    generation: number;
    blockedUntil: number;
    cooldown: Promise<void>;
    probe?: Deferred;
};

function createDeferred(): Deferred {
    let resolve!: () => void;
    const promise = new Promise<void>(complete => { resolve = complete; });
    return { promise, resolve };
}

async function waitUntilSettled(
    promise: Promise<void>,
    isCancelled: () => boolean
): Promise<boolean> {
    while (true) {
        if (isCancelled())
            return false;
        const settled = await Promise.race([
            promise.then(() => true),
            new Promise<false>(resolve => setTimeout(() => resolve(false), 250))
        ]);
        if (settled)
            return true;
    }
}

/**
 * Owns the small amount of process-local state used to coordinate retries that
 * share one provider quota lane. Nothing is persisted and no lane can contain a
 * permanent closed flag: every cooldown is a bounded delay and every probe is
 * released by the caller in a finally/catch path.
 */
export class ProviderCapacityCoordinator {
    private readonly lanes = new Map<string, ProviderCapacityLane>();
    private readonly waitingByLane = new Map<string, number>();
    private nextGeneration = 1;

    public constructor(private readonly maximumCooldownMs = 120_000) {
    }

    public buildLaneKey(route: ProviderCapacityRoute): string {
        return [
            route.provider?.baseUrl?.trim().toLowerCase() ?? "copilot",
            route.provider?.type?.trim().toLowerCase() ?? "copilot",
            route.profileId?.trim().toLowerCase() ?? "default",
            route.model?.trim().toLowerCase() ?? "auto"
        ].join("|");
    }

    public observeThrottle(route: ProviderCapacityRoute, requestedCooldownMs: number): {
        key: string;
        cooldownMs: number;
    } {
        const key = this.buildLaneKey(route);
        const cooldownMs = Math.max(0, Math.min(
            this.maximumCooldownMs,
            Number.isFinite(requestedCooldownMs) ? requestedCooldownMs : this.maximumCooldownMs));
        const existing = this.lanes.get(key);
        if (!existing) {
            this.lanes.set(key, {
                generation: this.nextGeneration++,
                blockedUntil: Date.now() + cooldownMs,
                cooldown: new Promise<void>(resolve => setTimeout(resolve, cooldownMs))
            });
        }
        return {
            key,
            cooldownMs: existing
                ? Math.max(0, existing.blockedUntil - Date.now())
                : cooldownMs
        };
    }

    public async waitForProbe(
        key: string,
        isCancelled: () => boolean
    ): Promise<ProviderCapacityPermit | null> {
        this.waitingByLane.set(key, (this.waitingByLane.get(key) ?? 0) + 1);
        try {
            while (true) {
                const lane = this.lanes.get(key);
                if (!lane)
                    return { key, generation: 0, probe: false };
                if (!await waitUntilSettled(lane.cooldown, isCancelled))
                    return null;

                const current = this.lanes.get(key);
                if (!current || current !== lane)
                    continue;
                if (!current.probe) {
                    current.probe = createDeferred();
                    return { key, generation: current.generation, probe: true };
                }
                if (!await waitUntilSettled(current.probe.promise, isCancelled))
                    return null;
            }
        }
        finally {
            const remaining = (this.waitingByLane.get(key) ?? 1) - 1;
            if (remaining > 0)
                this.waitingByLane.set(key, remaining);
            else
                this.waitingByLane.delete(key);
        }
    }

    public reportSuccess(permit: ProviderCapacityPermit | undefined): void {
        if (!permit?.probe)
            return;
        const lane = this.lanes.get(permit.key);
        if (!lane || lane.generation !== permit.generation)
            return;
        const completedProbe = lane.probe;
        if ((this.waitingByLane.get(permit.key) ?? 0) > 0)
            lane.probe = undefined;
        else
            this.lanes.delete(permit.key);
        completedProbe?.resolve();
    }

    public reportThrottle(
        permit: ProviderCapacityPermit | undefined,
        route: ProviderCapacityRoute,
        requestedCooldownMs: number
    ): { key: string; cooldownMs: number } {
        if (permit?.probe) {
            const lane = this.lanes.get(permit.key);
            if (lane && lane.generation === permit.generation) {
                this.lanes.delete(permit.key);
                lane.probe?.resolve();
            }
        }
        return this.observeThrottle(route, requestedCooldownMs);
    }

    /** A non-throttle probe failure must never strand the lane. */
    public reportFailure(permit: ProviderCapacityPermit | undefined): void {
        this.reportSuccess(permit);
    }
}
