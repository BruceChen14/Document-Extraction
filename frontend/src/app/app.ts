import { Component, OnInit, effect, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { ApiService } from './core/services/api.service';
import { ApiConfigService } from './core/services/api-config.service';

@Component({
  selector: 'app-root',
  standalone: true,
  imports: [RouterOutlet, RouterLink, RouterLinkActive, FormsModule],
  templateUrl: './app.html',
  styleUrl: './app.css',
})
export class App implements OnInit {
  private readonly api = inject(ApiService);
  readonly apiConfig = inject(ApiConfigService);

  apiHealthy = signal<boolean | null>(null);
  showConnectPanel = signal(false);
  backendUrlInput = signal('');
  shareNotice = signal<string | null>(null);

  private initialized = false;

  constructor() {
    effect(() => {
      const ver = this.apiConfig.connectionVersion();
      if (this.initialized && ver > 0) {
        this.syncInputFromConfig();
        this.checkHealth();
      }
    });
  }

  ngOnInit(): void {
    this.initialized = true;
    this.syncInputFromConfig();
    this.checkHealth();
  }

  checkHealth(): void {
    this.apiHealthy.set(null);
    this.api.getHealth().subscribe({
      next: (res) => this.apiHealthy.set(res.status === 'Healthy'),
      error: () => this.apiHealthy.set(false),
    });
  }

  toggleConnectPanel(): void {
    const next = !this.showConnectPanel();
    this.showConnectPanel.set(next);
    if (next) {
      this.syncInputFromConfig();
      this.shareNotice.set(null);
    }
  }

  saveBackendUrl(): void {
    this.apiConfig.setCustomBackendUrl(this.backendUrlInput());
  }

  applyPreset(url: string): void {
    this.backendUrlInput.set(url);
    this.saveBackendUrl();
  }

  resetBackendUrl(): void {
    this.apiConfig.resetToDefault();
  }

  copyShareLink(): void {
    const link = this.apiConfig.buildShareableUrl();
    if (!link) return;
    navigator.clipboard?.writeText(link).then(() => {
      this.shareNotice.set('Copied shareable link!');
      setTimeout(() => this.shareNotice.set(null), 2500);
    });
  }

  private syncInputFromConfig(): void {
    const base = this.apiConfig.apiBaseUrl();
    this.backendUrlInput.set(base === '/api' ? '/api' : base.replace(/\/api$/i, ''));
  }
}
