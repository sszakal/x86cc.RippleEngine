import { Component, effect, inject, signal } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { RippleLogoComponent } from './core/ripple-logo.component';
import { SessionStore } from './core/session.store';
import { TriggersStore } from './core/triggers.store';

const COLLAPSE_KEY = 'ripple.sidebar.collapsed';
const THEME_KEY = 'ripple.theme';

@Component({
  selector: 'app-root',
  standalone: true,
  imports: [RouterOutlet, RouterLink, RouterLinkActive, RippleLogoComponent],
  template: `
    <div class="flex h-full">
      <!-- Sidebar: toggles between expanded (w-64, labels) and compact (w-20, icons only) -->
      <aside
        class="flex shrink-0 flex-col border-r border-gray-200 bg-white py-6 transition-all duration-200"
        [class.w-64]="!collapsed()" [class.px-5]="!collapsed()"
        [class.w-20]="collapsed()" [class.px-3]="collapsed()">
        <!--
          The mark stays in the collapsed rail (only the wordmark drops) so the rail keeps an identity. w-20
          can't fit the 36px mark and the 32px button side by side, so the header stacks into a column at that
          width.
        -->
        <div class="mb-8 flex items-center px-1"
             [class.justify-between]="!collapsed()"
             [class.flex-col]="collapsed()" [class.gap-3]="collapsed()">
          <div class="flex items-center gap-2">
            <app-ripple-logo />
            @if (!collapsed()) {
              <div class="text-lg font-semibold text-gray-900">Ripple</div>
            }
          </div>
          <button type="button" (click)="toggleSidebar()"
                  [attr.aria-label]="collapsed() ? 'Expand sidebar' : 'Collapse sidebar'"
                  [title]="collapsed() ? 'Expand' : 'Collapse'"
                  class="flex h-8 w-8 items-center justify-center rounded-lg text-gray-500 hover:bg-gray-100">
            <svg class="h-4 w-4 transition-transform" [class.rotate-180]="collapsed()"
                 viewBox="0 0 20 20" fill="currentColor" aria-hidden="true">
              <path fill-rule="evenodd" d="M12.79 5.23a.75.75 0 0 1 0 1.06L9.06 10l3.73 3.71a.75.75 0 1 1-1.06 1.06l-4.25-4.24a.75.75 0 0 1 0-1.06l4.25-4.24a.75.75 0 0 1 1.06 0Z" clip-rule="evenodd" />
            </svg>
          </button>
        </div>
        <!--
          Nav icons are hand-drawn to the same rules as the logo (see ripple-logo.component.ts): 24px grid,
          1.6 stroke, round caps, and one filled "drop" accent each. They're stroked in currentColor, so unlike
          the emoji they replaced they pick up the active/hover text colour.
        -->
        <nav class="space-y-1">
          <a routerLink="/metrics" routerLinkActive="bg-brand-50 text-brand-700"
             [title]="collapsed() ? 'Metrics' : ''"
             class="flex items-center gap-3 rounded-lg px-3 py-2 text-sm font-medium text-gray-600 hover:bg-gray-50"
             [class.justify-center]="collapsed()">
            <!-- Metrics: a trend line, its latest point called out as the drop. -->
            <svg class="h-5 w-5 shrink-0" viewBox="0 0 24 24" fill="none" stroke="currentColor"
                 stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
              <path d="M3.5 16.5 9 11l4 4 7.5-8.5" />
              <circle cx="20.5" cy="6.5" r="2.1" fill="currentColor" stroke="none" />
            </svg>
            @if (!collapsed()) { <span>Metrics</span> }
          </a>
          <a routerLink="/waves" routerLinkActive="bg-brand-50 text-brand-700"
             [title]="collapsed() ? 'Waves' : ''"
             class="flex items-center gap-3 rounded-lg px-3 py-2 text-sm font-medium text-gray-600 hover:bg-gray-50"
             [class.justify-center]="collapsed()">
            <!-- Waves: three crests, the outer two faded — the logo's rings fade outward the same way. -->
            <svg class="h-5 w-5 shrink-0" viewBox="0 0 24 24" fill="none" stroke="currentColor"
                 stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
              <!-- Identical phase on every row, so the crests stay parallel and can't collide. -->
              <path d="M3 7q3-4 6 0t6 0t6 0" opacity=".45" />
              <path d="M3 12q3-4 6 0t6 0t6 0" />
              <path d="M3 17q3-4 6 0t6 0t6 0" opacity=".45" />
            </svg>
            @if (!collapsed()) { <span>Waves</span> }
          </a>
          <a routerLink="/triggers" routerLinkActive="bg-brand-50 text-brand-700" #triggersLink="routerLinkActive"
             (click)="revealGroups.set(collapsed())"
             [title]="collapsed() ? 'Triggers' : ''"
             class="flex items-center gap-3 rounded-lg px-3 py-2 text-sm font-medium text-gray-600 hover:bg-gray-50"
             [class.justify-center]="collapsed()">
            <!-- Triggers: a drop about to land, with the ripple it will start. -->
            <svg class="h-5 w-5 shrink-0" viewBox="0 0 24 24" fill="none" stroke="currentColor"
                 stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
              <path d="M12 3q3.4 4 3.4 6.3a3.4 3.4 0 0 1-6.8 0Q8.6 7 12 3Z" fill="currentColor" stroke="none" />
              <path d="M7.5 16.5q4.5 2.4 9 0" />
              <path d="M4 19q8 4 16 0" opacity=".45" />
            </svg>
            @if (!collapsed()) { <span>Triggers</span> }
          </a>
          <!-- The trigger groups, while on that page. A single group needs no navigation. -->
          @if (triggersLink.isActive && !collapsed() && triggers.groups().length > 1) {
            <div class="ml-5 space-y-1 border-l border-gray-200 pl-3" role="group" aria-label="Trigger groups">
              @for (g of triggers.groups(); track g) {
                <a [routerLink]="['/triggers', g]" routerLinkActive="bg-brand-50 font-medium" ariaCurrentWhenActive="page"
                   class="block truncate rounded-lg px-3 py-1.5 text-sm text-gray-600 hover:bg-gray-50" [title]="g">{{ g }}</a>
              }
            </div>
          }
          <a routerLink="/settings" routerLinkActive="bg-brand-50 text-brand-700"
             [title]="collapsed() ? 'Settings' : ''"
             class="flex items-center gap-3 rounded-lg px-3 py-2 text-sm font-medium text-gray-600 hover:bg-gray-50"
             [class.justify-center]="collapsed()">
            <!-- Settings: sliders rather than a gear — thin rails suit the stroke weight, and the page really
                 is a rack of per-type knobs (batch size, gap, max attempts). -->
            <svg class="h-5 w-5 shrink-0" viewBox="0 0 24 24" fill="none" stroke="currentColor"
                 stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
              <path d="M4 8.5h16M4 15.5h16" />
              <circle cx="9" cy="8.5" r="2.4" fill="currentColor" stroke="none" />
              <circle cx="16" cy="15.5" r="2.4" fill="currentColor" stroke="none" />
            </svg>
            @if (!collapsed()) { <span>Settings</span> }
          </a>
        </nav>
        <div class="flex-1"></div>
        <!-- Only for a dashboard with access policies: who is signed in, or a way to do so. -->
        @if (session.session(); as s) {
          @if (s.canSignIn && s.user) {
            <div class="mb-2 border-t border-gray-200 pt-3">
              @if (!collapsed()) {
                <div class="truncate px-3 text-sm font-medium text-gray-700" [title]="s.user">{{ s.user }}</div>
                @if (!s.canOperate) { <div class="px-3 text-xs text-gray-500">View only</div> }
              }
              <!-- A real form post, not fetch: signing out redirects through the identity provider. -->
              <form method="post" action="/api/session/sign-out">
                <button type="submit" [title]="collapsed() ? 'Sign out ' + s.user : ''" [attr.aria-label]="'Sign out ' + s.user"
                        class="flex w-full items-center gap-3 rounded-lg px-3 py-2 text-sm text-gray-600 hover:bg-gray-50"
                        [class.justify-center]="collapsed()">
                  <svg class="h-5 w-5 shrink-0" viewBox="0 0 24 24" fill="none" stroke="currentColor"
                       stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
                    <path d="M10 4H6a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h4M15 8l4 4-4 4M19 12h-9" />
                  </svg>
                  @if (!collapsed()) { <span>Sign out</span> }
                </button>
              </form>
            </div>
          } @else if (s.canSignIn) {
            <a [href]="session.signInUrl()" [title]="collapsed() ? 'Sign in' : ''" aria-label="Sign in"
               class="mb-2 flex items-center gap-3 rounded-lg px-3 py-2 text-sm text-gray-600 hover:bg-gray-50"
               [class.justify-center]="collapsed()">
              <svg class="h-5 w-5 shrink-0" viewBox="0 0 24 24" fill="none" stroke="currentColor"
                   stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
                <path d="M14 4h4a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-4M10 8l4 4-4 4M14 12H4" />
              </svg>
              @if (!collapsed()) { <span>Sign in</span> }
            </a>
          }
        }
        <button type="button" (click)="toggleTheme()"
                [attr.aria-label]="dark() ? 'Switch to light theme' : 'Switch to dark theme'"
                [attr.aria-pressed]="dark()"
                [title]="dark() ? 'Switch to light theme' : 'Switch to dark theme'"
                class="flex items-center justify-center rounded-lg px-3 py-2 text-gray-600"
                [class.justify-center]="collapsed()">
          @if (dark()) {
            <svg class="h-5 w-5 shrink-0" viewBox="0 0 24 24" fill="none" stroke="currentColor"
                 stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
              <circle cx="12" cy="12" r="4" />
              <path d="M12 2v2m0 16v2M4.93 4.93l1.42 1.42m11.3 11.3 1.42 1.42M2 12h2m16 0h2M4.93 19.07l1.42-1.42m11.3-11.3 1.42-1.42" />
            </svg>
          } @else {
            <svg class="h-5 w-5 shrink-0" viewBox="0 0 24 24" fill="none" stroke="currentColor"
                 stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
              <path d="M20.2 15.2A8.5 8.5 0 0 1 8.8 3.8 8.5 8.5 0 1 0 20.2 15.2Z" />
            </svg>
          }
        </button>
      </aside>

      <!-- Main -->
      <div class="flex min-w-0 flex-1 flex-col">
        @if (session.expired()) {
          <!-- A new tab, so whatever is typed on this page survives. -->
          <div role="alert" class="border-b border-amber-300 bg-amber-50 px-6 py-3 text-sm text-amber-700">
            You are signed out.
            <a [href]="session.signInUrl()" target="_blank" rel="noopener" class="font-medium underline">Sign in in a new tab</a>,
            then come back and try again.
          </div>
        }
        <main class="flex-1 overflow-y-auto p-6">
          <router-outlet />
        </main>
      </div>
    </div>
  `
})
export class AppComponent {
  readonly collapsed = signal(localStorage.getItem(COLLAPSE_KEY) === '1');
  readonly dark = signal(localStorage.getItem(THEME_KEY) === 'dark');

  readonly session = inject(SessionStore);
  readonly triggers = inject(TriggersStore);
  /** Triggers was clicked in the icon-only rail, which has no room for its groups. */
  readonly revealGroups = signal(false);

  constructor() {
    this.applyTheme();
    this.session.load();
    // Open the sidebar for that click once there turn out to be groups to show. Not saved: the user's own
    // collapsed/expanded choice still applies next time.
    effect(() => {
      if (this.revealGroups() && this.triggers.loaded()) {
        this.revealGroups.set(false);
        if (this.triggers.groups().length > 1) {
          this.collapsed.set(false);
        }
      }
    });
  }

  toggleSidebar(): void {
    this.collapsed.update((c) => !c);
    localStorage.setItem(COLLAPSE_KEY, this.collapsed() ? '1' : '0');
  }

  toggleTheme(): void {
    this.dark.update((isDark) => !isDark);
    localStorage.setItem(THEME_KEY, this.dark() ? 'dark' : 'light');
    this.applyTheme();
  }

  private applyTheme(): void {
    document.documentElement.classList.toggle('dark', this.dark());
  }
}
