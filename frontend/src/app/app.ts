import { Component, OnInit, inject, signal } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { ApiService } from './core/services/api.service';

@Component({
  selector: 'app-root',
  standalone: true,
  imports: [RouterOutlet, RouterLink, RouterLinkActive],
  templateUrl: './app.html',
  styleUrl: './app.css',
})
export class App implements OnInit {
  private readonly api = inject(ApiService);

  apiHealthy = signal<boolean | null>(null);

  ngOnInit(): void {
    this.api.getHealth().subscribe({
      next: (res) => this.apiHealthy.set(res.status === 'Healthy'),
      error: () => this.apiHealthy.set(false),
    });
  }
}
