// Gemini's service-supervision idea, restricted to confirmed missing IPC ports.
// No timer, no Tizen calls, and no effect on a healthy TCP or capture session.
const MISSING_GRACE_MS = 4000;
const MAX_POLL_GAP_MS = 2500;
const HEALTHY_RESET_MS = 10000;
const RETRY_DELAYS_MS = [10000, 20000, 40000];

export function isMissingServicePort(error: unknown): boolean {
  return typeof error === 'object' && error !== null && 'name' in error &&
    error.name === 'NotFoundError';
}

export class ServiceRecovery {
  private missingSince: number | null = null;
  private lastMissing: number | null = null;
  private healthySince: number | null = null;
  private lastHealthy: number | null = null;
  private retryAt = 0;
  private attempts = 0;
  private paused = false;

  portPresent() {
    this.missingSince = this.lastMissing = null;
  }

  unavailable() {
    this.portPresent();
    this.healthySince = this.lastHealthy = null;
  }

  status(now: number, paused: boolean) {
    this.portPresent();
    this.paused = paused;
    if (this.lastHealthy === null || now - this.lastHealthy > MAX_POLL_GAP_MS)
      this.healthySince = now;
    this.lastHealthy = now;
    if (this.healthySince !== null && now - this.healthySince >= HEALTHY_RESET_MS) {
      this.attempts = 0;
      this.retryAt = 0;
    }
  }

  // Call only from the existing visible status poll, never for a port that is
  // present but silent. The grace period requires consecutive observations;
  // leaving the launcher in the background does not count towards it.
  missing(now: number, launchPending: boolean): boolean {
    this.healthySince = this.lastHealthy = null;
    if (this.lastMissing === null || now - this.lastMissing > MAX_POLL_GAP_MS)
      this.missingSince = now;
    this.lastMissing = now;
    if (this.paused || launchPending || this.attempts >= RETRY_DELAYS_MS.length ||
        now < this.retryAt || this.missingSince === null ||
        now - this.missingSince < MISSING_GRACE_MS) return false;
    this.retryAt = now + RETRY_DELAYS_MS[this.attempts++];
    return true;
  }

  manualStart(now: number) {
    this.paused = false;
    this.portPresent();
    // An explicit user request is allowed, but do not immediately follow it
    // with an automatic request while the platform is starting the service.
    this.attempts = 0;
    this.retryAt = now + RETRY_DELAYS_MS[0];
  }
}
