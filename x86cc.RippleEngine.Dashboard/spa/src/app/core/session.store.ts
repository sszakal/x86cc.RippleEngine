import { HttpErrorResponse, HttpInterceptorFn, HttpResponse } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { catchError, tap, throwError } from 'rxjs';
import { RippleApiService } from './ripple-api.service';
import { Session } from './models';

const REDIRECTED_KEY = 'ripple.signin.at';

/** Who is signed in and whether they may change anything. The server enforces both; this only shapes the UI. */
@Injectable({ providedIn: 'root' })
export class SessionStore {
  private readonly api = inject(RippleApiService);

  readonly session = signal<Session | null>(null);
  private readonly failed = signal(false);

  /** If the session can't be read, offer the actions anyway: the server refuses what isn't allowed. */
  readonly canOperate = computed(() => this.session()?.canOperate ?? this.failed());
  /** Known to be view-only, as opposed to not known yet. */
  readonly viewOnly = computed(() => this.session()?.canOperate === false);
  /** The session ended while the page was open. */
  readonly expired = signal(false);

  load(): void {
    this.api.getSession().subscribe({
      next: (s) => this.session.set(s),
      error: () => this.failed.set(true)
    });
  }

  signInUrl(): string {
    return `/api/session/sign-in?returnUrl=${encodeURIComponent(location.pathname + location.search)}`;
  }

  /**
   * A read can simply go through sign-in and come back. A write can't, since leaving the page would lose what was
   * typed, so that shows a banner instead. So does a 401 right after a sign-in: something is wrong with the
   * session itself, and redirecting again would loop.
   */
  signedOut(isRead: boolean): void {
    const justTried = Date.now() - Number(sessionStorage.getItem(REDIRECTED_KEY) ?? 0) < 15_000;
    if (!isRead || justTried || this.expired()) {
      this.expired.set(true);
      return;
    }
    sessionStorage.setItem(REDIRECTED_KEY, String(Date.now()));
    location.assign(this.signInUrl());
  }

  /** Any answer that isn't a 401 means they signed in again, perhaps as someone else. */
  signedIn(): void {
    if (this.expired()) {
      this.expired.set(false);
      this.load();
    }
  }
}

export const sessionInterceptor: HttpInterceptorFn = (req, next) => {
  const session = inject(SessionStore);
  return next(req).pipe(
    tap((event) => {
      if (event instanceof HttpResponse) {
        session.signedIn();
      }
    }),
    catchError((e: HttpErrorResponse) => {
      if (e.status === 401) {
        session.signedOut(req.method === 'GET');
      }
      return throwError(() => e);
    })
  );
};
