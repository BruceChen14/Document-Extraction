import { Injectable, computed, signal } from '@angular/core';

const STORAGE_KEY = 'doc_extraction_api_base_url';
const DEFAULT_LOCAL_PC_API = 'http://127.0.0.1:5106/api';

@Injectable({ providedIn: 'root' })
export class ApiConfigService {
  readonly isRemoteHost = computed(() => {
    if (typeof window === 'undefined') return false;
    const host = window.location.hostname.toLowerCase();
    return host !== 'localhost' && host !== '127.0.0.1' && host !== '';
  });

  private readonly customBaseUrl = signal<string | null>(this.loadInitialCustomUrl());

  /**
   * Effective API base URL (always ends with /api, no trailing slash).
   * - Local dev server (localhost/127.0.0.1): defaults to '/api' (proxied via proxy.conf.json).
   * - Remote static host (e.g. GitHub Pages): defaults to 'http://127.0.0.1:5106/api' unless overridden.
   */
  readonly apiBaseUrl = computed<string>(() => {
    const custom = this.customBaseUrl();
    if (custom) return custom;
    return this.isRemoteHost() ? DEFAULT_LOCAL_PC_API : '/api';
  });

  /**
   * Human-friendly display URL (without trailing /api for absolute URLs).
   */
  readonly displayOrigin = computed<string>(() => {
    const base = this.apiBaseUrl();
    if (base === '/api') return 'Local Dev Proxy (/api)';
    return base.replace(/\/api$/i, '');
  });

  /**
   * Increments whenever the user saves or resets the backend URL so views can reload.
   */
  readonly connectionVersion = signal<number>(0);

  setCustomBackendUrl(rawInput: string): string {
    const normalized = this.normalizeBaseUrl(rawInput);
    if (!normalized) {
      this.resetToDefault();
      return this.apiBaseUrl();
    }
    this.customBaseUrl.set(normalized);
    this.persist(normalized);
    this.connectionVersion.update((v) => v + 1);
    return normalized;
  }

  resetToDefault(): void {
    this.customBaseUrl.set(null);
    try {
      window.localStorage.removeItem(STORAGE_KEY);
    } catch {
      // Ignore storage failures in restricted contexts
    }
    this.connectionVersion.update((v) => v + 1);
  }

  buildShareableUrl(): string {
    if (typeof window === 'undefined') return '';
    const origin = this.apiBaseUrl().replace(/\/api$/i, '');
    const basePage = `${window.location.origin}${window.location.pathname}`;
    if (!origin || origin === '') {
      return basePage;
    }
    return `${basePage}#/results?api=${encodeURIComponent(origin)}`;
  }

  normalizeBaseUrl(rawInput: string): string | null {
    const trimmed = (rawInput || '').trim();
    if (!trimmed) return null;

    if (trimmed === '/api' || trimmed === '/api/') {
      return '/api';
    }

    let cleaned = trimmed.replace(/\/+$/, '');
    if (!/^https?:\/\//i.test(cleaned) && !cleaned.startsWith('/')) {
      cleaned = `https://${cleaned}`;
    }

    if (!/\/api$/i.test(cleaned)) {
      cleaned = `${cleaned}/api`;
    }
    return cleaned;
  }

  private loadInitialCustomUrl(): string | null {
    if (typeof window === 'undefined') return null;

    // 1. Check query parameter (?api=...) in either search or hash fragment
    const fromQuery = this.readApiParamFromLocation();
    if (fromQuery) {
      const normalized = this.normalizeBaseUrl(fromQuery);
      if (normalized) {
        this.persist(normalized);
        return normalized;
      }
    }

    // 2. Fallback to localStorage
    try {
      const stored = window.localStorage.getItem(STORAGE_KEY);
      if (stored) {
        return this.normalizeBaseUrl(stored);
      }
    } catch {
      // Ignore storage access errors
    }

    return null;
  }

  private readApiParamFromLocation(): string | null {
    try {
      const searchParams = new URLSearchParams(window.location.search);
      const direct = searchParams.get('api');
      if (direct) return direct;

      const hash = window.location.hash || '';
      const qIdx = hash.indexOf('?');
      if (qIdx >= 0) {
        const hashParams = new URLSearchParams(hash.slice(qIdx + 1));
        return hashParams.get('api');
      }
    } catch {
      // Ignore malformed URLs
    }
    return null;
  }

  private persist(normalizedUrl: string): void {
    try {
      window.localStorage.setItem(STORAGE_KEY, normalizedUrl);
    } catch {
      // Ignore storage errors
    }
  }
}
