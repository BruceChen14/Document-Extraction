import { Routes } from '@angular/router';
import { ExtractionResultsComponent } from './features/extraction-results/extraction-results.component';
import { ReviewQueueComponent } from './features/review-queue/review-queue.component';
import { ReviewWorkspaceComponent } from './features/review-workspace/review-workspace.component';
import { DocumentListComponent } from './features/document-list/document-list.component';
import { DocumentDetailComponent } from './features/document-detail/document-detail.component';
import { MetricsDashboardComponent } from './features/metrics-dashboard/metrics-dashboard.component';

export const routes: Routes = [
  { path: '', redirectTo: 'results', pathMatch: 'full' },
  { path: 'results', component: ExtractionResultsComponent },
  { path: 'results/:docId', component: ExtractionResultsComponent },
  { path: 'reviews', component: ReviewQueueComponent },
  { path: 'reviews/:docId', component: ReviewWorkspaceComponent },
  { path: 'documents', component: DocumentListComponent },
  { path: 'documents/:docId', component: DocumentDetailComponent },
  { path: 'metrics', component: MetricsDashboardComponent },
  { path: '**', redirectTo: 'results' },
];
