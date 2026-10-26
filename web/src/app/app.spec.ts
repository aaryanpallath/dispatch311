import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { App } from './app';

describe('App', () => {
  let http: HttpTestingController;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    }).compileComponents();
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  function start() {
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    http.expectOne('/api/policy').flush([
      { type: 'Street Light Out Complaint', mode: 'auto', radiusMeters: 0, windowHours: 720 },
      { type: 'Pothole in Street Complaint', mode: 'suggest', radiusMeters: 15, windowHours: 168 },
    ]);
    http.expectOne('/api/queue').flush([
      { request: { id: 'SR-0000001', type: 'Street Light Out Complaint', created: '2026-09-01T12:00:00Z', lat: 41.9, lon: -87.6,
                   address: '100 W MADISON ST', status: 'open', parentId: null, suggestedParentId: null, mergeMode: null }, duplicates: 2 },
    ]);
    fixture.detectChanges();
    return fixture;
  }

  it('shows the policy modes and the open queue', () => {
    const el = start().nativeElement as HTMLElement;
    expect(el.textContent).toContain('Pothole in Street Complaint (suggest)');
    expect(el.querySelector('[data-testid="dupes"]')?.textContent).toBe('2');
  });

  it('submits a request and offers confirm/reject for a suggested duplicate', () => {
    const fixture = start();
    const app = fixture.componentInstance;
    app.form = { type: 'Pothole in Street Complaint', lat: 41.9, lon: -87.6, address: '  ' };
    app.submit();
    const req = http.expectOne('/api/requests');
    expect(req.request.body).toEqual({ type: 'Pothole in Street Complaint', lat: 41.9, lon: -87.6, address: null });
    req.flush({ id: 'SR-0000002', decision: 'suggested', parentId: 'SR-0000001', distanceMeters: 9.6, ageHours: 1.5 });
    http.expectOne('/api/queue').flush([]);
    fixture.detectChanges();
    const result = (fixture.nativeElement as HTMLElement).querySelector('[data-testid="result"]')!;
    expect(result.textContent).toContain('SR-0000002 may duplicate SR-0000001');
    expect(result.textContent).toContain('Confirm duplicate');

    app.confirm('SR-0000002');
    http.expectOne('/api/requests/SR-0000002/confirm').flush({});
    http.expectOne('/api/queue').flush([]);
  });

  it('shows the API validation message', () => {
    const fixture = start();
    fixture.componentInstance.submit();
    http.expectOne('/api/requests').flush(
      { errors: { location: ['a location or a street address is required'] } }, { status: 400, statusText: 'Bad Request' });
    fixture.detectChanges();
    expect((fixture.nativeElement as HTMLElement).querySelector('.error')?.textContent)
      .toContain('location: a location or a street address is required');
  });
});
