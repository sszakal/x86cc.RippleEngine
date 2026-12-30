import { DecimalPipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { Component, DestroyRef, OnInit, computed, effect, inject, input, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { RippleApiService } from '../core/ripple-api.service';
import { Trigger, TriggerField, TriggerFired, TriggerValue } from '../core/models';
import { SessionStore } from '../core/session.store';
import { TriggersStore } from '../core/triggers.store';

/** How long Run stays locked after a success: a trigger returns so fast that a second click is easily a mistake. */
const COOLDOWN_SECONDS = 3;

interface FormState {
  values: Record<string, TriggerValue>;
  /** Kept across a retry of the same submit (so it can't create a second wave), dropped on any edit or success. */
  requestId: string | null;
  running: boolean;
  /** Seconds until Run unlocks after a success; 0 = unlocked. */
  cooldown: number;
  error: string | null;
  fieldErrors: Record<string, string[]>;
  fired: TriggerFired | null;
}

/**
 * One group of the registered triggers (the sidebar lists the groups), each with a form drawn from its field descriptors — there is no per-trigger code here:
 * adding a trigger (or a field) on the server is enough for it to show up.
 */
@Component({
  selector: 'app-triggers',
  standalone: true,
  imports: [DecimalPipe, RouterLink],
  styles: [
    `
      /* Drains across the button while it is locked after a run. */
      .cooldown { animation: cooldown linear forwards; transform-origin: left; }
      @keyframes cooldown { from { transform: scaleX(1); } to { transform: scaleX(0); } }
      @media (prefers-reduced-motion: reduce) { .cooldown { display: none; } }
    `
  ],
  template: `
    <div class="mb-6">
      <h1 class="text-2xl font-semibold text-gray-900">
        {{ store.groups().length > 1 && group() ? 'Triggers: ' + group() : 'Triggers' }}
      </h1>
      <p class="mt-1 text-sm text-gray-500">Start a wave by hand. Running a trigger creates its ripples right away.</p>
    </div>

    @if (store.error()) {
      <div class="mb-4 rounded-lg border border-red-200 bg-red-50 px-4 py-2 text-sm text-red-700">{{ store.error() }}</div>
    }

    <div class="max-w-3xl space-y-4">
      @for (t of visible(); track t.name) {
        <div class="card">
          <button type="button" class="flex w-full items-start justify-between gap-4 text-left"
                  [attr.aria-expanded]="open() === t.name" (click)="toggle(t.name)">
            <span>
              <span class="block text-sm font-medium text-gray-700">{{ t.title }}</span>
              @if (t.description) { <span class="mt-1 block text-xs text-gray-500">{{ t.description }}</span> }
            </span>
            <span class="shrink-0 font-mono text-[11px] text-gray-400">{{ t.name }}</span>
          </button>

          @if (open() === t.name && forms()[t.name]; as f) {
            <!-- For a viewer every field is locked: readonly where HTML has it (text, number), else disabled. -->
            <form class="mt-4 space-y-4 border-t border-gray-100 pt-4" (submit)="run(t, $event)">
              @for (field of t.fields; track field.name) {
                @let id = t.name + '-' + field.name;
                <div>
                  @switch (field.kind) {
                    @case ('boolean') {
                      <label class="flex items-center gap-2 text-sm text-gray-700">
                        <input type="checkbox" [disabled]="session.viewOnly()" [checked]="f.values[field.name]" (change)="editChecked(t.name, field.name, $event)" />
                        {{ field.label }}
                      </label>
                    }
                    @case ('multiSelect') {
                      <fieldset>
                        <legend class="text-xs font-medium text-gray-600">{{ field.label }}{{ field.required ? ' *' : '' }}</legend>
                        <div class="mt-1 flex flex-wrap gap-x-5 gap-y-2">
                          @for (o of field.options; track o) {
                            <label class="flex items-center gap-2 text-sm text-gray-700">
                              <input type="checkbox" [disabled]="session.viewOnly()" [checked]="includes(f.values[field.name], o)"
                                     (change)="editChoice(t.name, field, o, $event)" />
                              {{ o }}
                            </label>
                          } @empty {
                            <span class="text-xs text-gray-400">Nothing to choose from.</span>
                          }
                        </div>
                      </fieldset>
                    }
                    @default {
                      <label [attr.for]="id" class="text-xs font-medium text-gray-600">{{ field.label }}{{ field.required ? ' *' : '' }}</label>
                      @if (field.kind === 'select') {
                        <select [id]="id" [disabled]="session.viewOnly()" [required]="field.required" (change)="edit(t.name, field.name, $event)"
                                [class]="session.viewOnly() ? 'bg-gray-100 text-gray-500' : 'bg-white text-gray-900'"
                                class="mt-1 block w-full max-w-sm rounded border border-gray-300 px-2 py-1.5 text-sm">
                          <option value="" [selected]="!f.values[field.name]"></option>
                          @for (o of field.options; track o) {
                            <option [value]="o" [selected]="f.values[field.name] === o">{{ o }}</option>
                          }
                        </select>
                      } @else {
                        <input [id]="id" [readOnly]="session.viewOnly()" [type]="field.kind === 'number' ? 'number' : 'text'" [required]="field.required"
                               [attr.min]="field.min" [attr.max]="field.max"
                               [attr.step]="field.kind === 'number' ? (field.integer ? 1 : 'any') : null"
                               [value]="f.values[field.name]" (input)="edit(t.name, field.name, $event)"
                               [class]="session.viewOnly() ? 'bg-gray-100 text-gray-500' : 'bg-white text-gray-900'"
                                class="mt-1 block w-full max-w-sm rounded border border-gray-300 px-2 py-1.5 text-sm" />
                      }
                    }
                  }
                  @if (field.description) { <p class="mt-1 text-xs text-gray-400">{{ field.description }}</p> }
                  @if (field.optionsError) { <p class="mt-1 text-xs text-red-600">Couldn't load the options: {{ field.optionsError }}</p> }
                  @for (message of f.fieldErrors[field.name]; track message) {
                    <p class="mt-1 text-xs text-red-600">{{ message }}</p>
                  }
                </div>
              }

              <div class="flex flex-wrap items-center gap-3">
                <button type="submit" [disabled]="f.running || f.cooldown > 0 || !session.canOperate()"
                        [class.disabled:opacity-50]="!f.cooldown"
                        class="relative overflow-hidden rounded-md bg-brand-600 px-4 py-1.5 text-sm font-medium tabular-nums text-white enabled:hover:bg-brand-700">
                  @if (f.cooldown) {
                    <span class="cooldown absolute inset-0 bg-black/30" [style.animation-duration.s]="cooldownSeconds" aria-hidden="true"></span>
                  }
                  <span class="relative">{{ f.running ? 'Creating ripples…' : f.cooldown ? 'Run again in ' + f.cooldown + '…' : 'Run' }}</span>
                </button>
                @if (session.viewOnly()) {
                  <span class="text-sm text-gray-500">You have view-only access, so you can't run triggers.</span>
                }
                @if (f.fired; as wave) {
                  <span class="text-sm text-gray-700" role="status">
                    Created <strong>{{ wave.name }}</strong> with {{ wave.rippleCount | number }} ripples.
                    <a [routerLink]="dayLink(wave)" class="font-medium text-brand-700 hover:underline">View today's waves</a>
                  </span>
                }
                @if (f.error) { <span class="text-sm text-red-600" role="alert">{{ f.error }}</span> }
              </div>
            </form>
          }
        </div>
      } @empty {
        @if (store.loaded() && !store.triggers().length) {
          <div class="card text-sm text-gray-500">
            No triggers registered. Implement <code class="text-xs">IRippleTrigger&lt;TRequest&gt;</code> and call
            <code class="text-xs">AddTriggersFromAssembly(…)</code> on the host that serves this dashboard.
          </div>
        }
      }
    </div>
  `
})
export class TriggersComponent implements OnInit {
  private readonly api = inject(RippleApiService);
  private readonly router = inject(Router);
  private readonly timers = new Map<string, ReturnType<typeof setInterval>>();
  protected readonly cooldownSeconds = COOLDOWN_SECONDS;
  readonly store = inject(TriggersStore);
  readonly session = inject(SessionStore);

  /** From the route; absent on a plain /triggers. */
  readonly group = input<string>();
  readonly visible = computed(() => this.store.triggers().filter((t) => t.group === this.group()));
  readonly forms = signal<Record<string, FormState>>({});
  readonly open = signal<string | null>(null);

  constructor() {
    inject(DestroyRef).onDestroy(() => this.timers.forEach((t) => clearInterval(t)));

    // Forms outlive a group switch: only a (re)load resets them.
    effect(() => this.forms.set(Object.fromEntries(this.store.triggers().map((t) => [t.name, this.blank(t)]))));

    effect(() => {
      const visible = this.visible();
      this.open.set(visible.length === 1 ? visible[0].name : null);
    });

    // No group in the URL, or one that no longer exists: show the first.
    effect(() => {
      const groups = this.store.groups();
      if (this.store.loaded() && groups.length && !groups.includes(this.group() ?? '')) {
        void this.router.navigate(['/triggers', groups[0]], { replaceUrl: true });
      }
    });
  }

  ngOnInit(): void {
    this.store.load();
  }

  toggle(name: string): void {
    this.open.update((o) => (o === name ? null : name));
  }

  includes(value: TriggerValue, option: string): boolean {
    return Array.isArray(value) && value.includes(option);
  }

  edit(trigger: string, field: string, ev: Event): void {
    this.setValue(trigger, field, (ev.target as HTMLInputElement | HTMLSelectElement).value);
  }

  editChecked(trigger: string, field: string, ev: Event): void {
    this.setValue(trigger, field, (ev.target as HTMLInputElement).checked);
  }

  editChoice(trigger: string, field: TriggerField, option: string, ev: Event): void {
    const checked = (ev.target as HTMLInputElement).checked;
    const current = this.forms()[trigger].values[field.name];
    // Rebuilt from the option list so the submitted order is the displayed one, not the click order.
    this.setValue(trigger, field.name,
      field.options.filter((o) => (o === option ? checked : this.includes(current, o))));
  }

  run(trigger: Trigger, ev: Event): void {
    ev.preventDefault();
    const form = this.forms()[trigger.name];
    if (form.running || form.cooldown > 0 || !this.session.canOperate()) {
      return;
    }
    const requestId = form.requestId ?? this.newId();
    this.patch(trigger.name, { requestId, running: true, error: null, fieldErrors: {}, fired: null });
    this.api.fireTrigger(trigger.name, { requestId, input: this.toInput(trigger, form.values) }).subscribe({
      next: (fired) => {
        this.patch(trigger.name, { running: false, requestId: null, fired });
        this.coolDown(trigger.name);
      },
      error: (e: HttpErrorResponse) => this.patch(trigger.name, { running: false, ...this.describe(trigger, e) })
    });
  }

  /** Only after a success: a failed run can be corrected and retried at once. */
  private coolDown(trigger: string): void {
    clearInterval(this.timers.get(trigger));
    this.patch(trigger, { cooldown: COOLDOWN_SECONDS });
    this.timers.set(trigger, setInterval(() => {
      const left = (this.forms()[trigger]?.cooldown ?? 0) - 1;
      if (left <= 0) {
        clearInterval(this.timers.get(trigger));
      }
      if (left >= 0) {
        this.patch(trigger, { cooldown: left });
      }
    }, 1000));
  }

  /** /waves/:year/:month/:day in the browser's timezone, like every other day link. */
  dayLink(wave: TriggerFired): (string | number)[] {
    const d = new Date(wave.createdAt);
    return ['/waves', d.getFullYear(), d.getMonth() + 1, d.getDate()];
  }

  private describe(trigger: Trigger, e: HttpErrorResponse): Pick<FormState, 'error' | 'fieldErrors'> {
    if (e.status === 0) {
      return {
        error: 'No answer from the server. The wave may still have been created: check Waves before running it again.',
        fieldErrors: {}
      };
    }
    const fieldErrors: Record<string, string[]> = e.error?.errors ?? {};
    const shown = trigger.fields.some((f) => fieldErrors[f.name]);
    const general = fieldErrors['']?.join(' ');
    return { error: general ?? (shown ? 'Check the fields above.' : (e.error?.error ?? 'The trigger failed.')), fieldErrors };
  }

  private blank(trigger: Trigger): FormState {
    const values: Record<string, TriggerValue> = {};
    for (const f of trigger.fields) {
      // Numbers are held (and sent) as their text, so a 64-bit id isn't rounded by a JS double on the way out.
      values[f.name] =
        f.kind === 'multiSelect' ? ((f.default as string[] | null) ?? [])
        : f.kind === 'boolean' ? f.default === true
        : f.default == null ? '' : String(f.default);
    }
    return { values, requestId: null, running: false, cooldown: 0, error: null, fieldErrors: {}, fired: null };
  }

  private toInput(trigger: Trigger, values: Record<string, TriggerValue>): Record<string, TriggerValue | null> {
    return Object.fromEntries(trigger.fields.map((f) => {
      const value = values[f.name];
      // Blank means "no value", except for a text field whose default is itself an empty string (not nullable).
      const blankIsNull = f.kind !== 'text' || f.default == null;
      return [f.name, value === '' && blankIsNull ? null : value];
    }));
  }

  private setValue(trigger: string, field: string, value: TriggerValue): void {
    const form = this.forms()[trigger];
    const { [field]: _, ...fieldErrors } = form.fieldErrors;
    this.patch(trigger, {
      values: { ...form.values, [field]: value }, requestId: null, fieldErrors, error: null, fired: null
    });
  }

  private patch(trigger: string, patch: Partial<FormState>): void {
    this.forms.update((all) => ({ ...all, [trigger]: { ...all[trigger], ...patch } }));
  }

  // Not crypto.randomUUID(): that only exists in a secure context, and dashboards are often plain http on an intranet.
  private newId(): string {
    return Array.from(crypto.getRandomValues(new Uint8Array(16)), (b) => b.toString(16).padStart(2, '0')).join('');
  }
}
