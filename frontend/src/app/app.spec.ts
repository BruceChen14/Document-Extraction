import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting, HttpTestingController } from '@angular/common/http/testing';
import { App } from './app';
import { routes } from './app.routes';

describe('App', () => {
  beforeEach(async () => {
    window.localStorage.removeItem('doc_extraction_api_base_url');
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [provideRouter(routes), provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
  });

  it('should create the app shell and check API health', () => {
    const fixture = TestBed.createComponent(App);
    const httpMock = TestBed.inject(HttpTestingController);
    fixture.detectChanges();

    const req = httpMock.expectOne('/api/health');
    req.flush({ status: 'Healthy', database: 'Connected', timestamp: '2026-12-29T00:00:00Z' });
    fixture.detectChanges();

    expect(fixture.componentInstance.apiHealthy()).toBe(true);
    const compiled = fixture.nativeElement as HTMLElement;
    expect(compiled.textContent).toContain('DocExtraction V2');
    expect(compiled.textContent).toContain('Extraction Results');
    expect(compiled.textContent).toContain('API Healthy');
    httpMock.verify();
  });
});
