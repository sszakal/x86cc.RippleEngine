import { Injectable, computed, inject, signal } from '@angular/core';
import { RippleApiService } from './ripple-api.service';
import { Trigger } from './models';

/** The registered triggers, shared by the Triggers page and the group links the sidebar shows under it. */
@Injectable({ providedIn: 'root' })
export class TriggersStore {
  private readonly api = inject(RippleApiService);

  readonly triggers = signal<Trigger[]>([]);
  readonly loaded = signal(false);
  readonly error = signal<string | null>(null);

  /** The distinct groups, in the server's (alphabetical) order. */
  readonly groups = computed(() => [...new Set(this.triggers().map((t) => t.group))]);

  /** Fetched on every visit to the page, not once: the options a trigger offers are computed per request. */
  load(): void {
    this.loaded.set(false);
    this.error.set(null);
    this.api.getTriggers().subscribe({
      next: ({ triggers }) => {
        this.triggers.set(triggers);
        this.loaded.set(true);
      },
      error: () => this.error.set('Loading the triggers failed.')
    });
  }
}
