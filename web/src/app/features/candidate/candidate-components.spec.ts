import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { problemDetailsInterceptor } from '../../core/http/http-interceptors';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { AuthService } from '../../core/auth/auth.service';
import { ApplyFormComponent } from './applications/apply-form';
import { CollectionSectionComponent } from './profile/collection-section';
import { COLLECTIONS } from './profile/collections.config';
import { ProfilePage } from './profile/profile.page';
import { signal } from '@angular/core';

function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideHttpClient(withInterceptors([problemDetailsInterceptor])),
      provideHttpClientTesting(),
      { provide: AuthService, useValue: { isAuthenticated: signal(true), isCandidate: signal(true) } },
    ],
  });
  return TestBed.inject(HttpTestingController);
}

describe('ApplyFormComponent', () => {
  it('reusa a Idempotency-Key no reenvio do mesmo corpo e troca quando o corpo muda', async () => {
    const ctrl = setup();
    const fixture = TestBed.createComponent(ApplyFormComponent);
    fixture.componentRef.setInput('jobId', 'job-1');
    await fixture.whenStable();
    const form = (fixture.componentInstance as unknown as { form: { patchValue(v: object): void } }).form;
    const submit = () => (fixture.componentInstance as unknown as { submit(): void }).submit();

    form.patchValue({ coverLetter: 'ola' });
    submit();
    const first = ctrl.expectOne('/api/jobs/job-1/applications');
    const key1 = first.request.headers.get('Idempotency-Key');
    expect(key1).toMatch(/^[0-9a-f-]{36}$/);
    first.flush(null, { status: 500, statusText: 'x' });

    submit(); // mesmo corpo: mesma chave (retry seguro)
    const second = ctrl.expectOne('/api/jobs/job-1/applications');
    expect(second.request.headers.get('Idempotency-Key')).toBe(key1);
    second.flush(null, { status: 500, statusText: 'x' });

    form.patchValue({ coverLetter: 'ola de novo' });
    submit(); // corpo diferente: chave nova
    const third = ctrl.expectOne('/api/jobs/job-1/applications');
    expect(third.request.headers.get('Idempotency-Key')).not.toBe(key1);
    expect(third.request.body).toEqual({ coverLetter: 'ola de novo', shareContactInfo: false, shareProfileDetails: false });
    third.flush({ id: 'a1' });
    ctrl.verify();
  });

  it('carta acima de 2000 caracteres nao e enviada', async () => {
    const ctrl = setup();
    const fixture = TestBed.createComponent(ApplyFormComponent);
    fixture.componentRef.setInput('jobId', 'job-1');
    await fixture.whenStable();
    const c = fixture.componentInstance as unknown as { form: { patchValue(v: object): void }; submit(): void };
    c.form.patchValue({ coverLetter: 'a'.repeat(2001) });
    c.submit();
    ctrl.expectNone('/api/jobs/job-1/applications');
  });
});

describe('CollectionSectionComponent', () => {
  it('cada secao valida obrigatorios, limites, URL e ordem de datas', () => {
    setup();
    const make = (name: string) => {
      const fixture = TestBed.createComponent(CollectionSectionComponent);
      fixture.componentRef.setInput('def', COLLECTIONS.find((c) => c.name === name));
      return fixture.componentInstance.buildForm();
    };
    const edu = make('education');
    expect(edu.invalid).toBe(true);
    edu.patchValue({ institution: 'USP', degree: 'BSc', startDate: '2020-01-01', endDate: '2019-01-01' });
    expect(edu.errors).toEqual({ dateOrder: true });
    edu.patchValue({ endDate: '2024-01-01' });
    expect(edu.valid).toBe(true);
    edu.patchValue({ description: 'x'.repeat(2001) });
    expect(edu.controls['description'].errors?.['maxlength']).toBeTruthy();

    const links = make('links');
    links.patchValue({ type: 'GitHub', url: 'javascript:alert(1)' });
    expect(links.controls['url'].errors).toEqual({ url: true });
    links.patchValue({ url: 'https://github.com/x' });
    expect(links.valid).toBe(true);

    expect(make('skills').controls['name'].hasError('required')).toBe(true);
  });
});

describe('ProfilePage', () => {
  it('404 no GET = criar perfil sem If-Match; 412 no PUT oferece recarregar', async () => {
    const ctrl = setup();
    const fixture = TestBed.createComponent(ProfilePage);
    fixture.detectChanges();
    ctrl.expectOne('/api/candidates/me/profile').flush({ title: 'nf' }, { status: 404, statusText: 'nf' });
    await fixture.whenStable();
    const page = fixture.componentInstance as unknown as { form: { patchValue(v: object): void }; save(): void };
    page.form.patchValue({ fullName: 'Ana' });
    page.save();
    const put = ctrl.expectOne({ method: 'PUT', url: '/api/candidates/me/profile' });
    expect(put.request.headers.has('If-Match')).toBe(false);
    put.flush({ title: 'Precondition Failed' }, { status: 412, statusText: 'x' });
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('alterado por outra pessoa');
    expect(fixture.nativeElement.textContent).toContain('Recarregar');
    ctrl.verify();
  });
});
