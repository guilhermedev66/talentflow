import { FocusInvalidDirective } from '../../../shared/ui/focus-invalid';
import { Component, OnInit, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { CandidateProfileApi } from '../../../api/candidate-profile.api';
import { ProfileInput, Visibility } from '../../../api/candidate-types';
import { ApiError } from '../../../core/http/api-error';
import { TranslatePipe } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { FieldComponent } from '../../../shared/ui/field';
import { describeError, emptyToNull, isStale, serverFieldErrors } from '../candidate-util';
import { CollectionSectionComponent } from './collection-section';
import { COLLECTIONS } from './collections.config';
import { ResumesSectionComponent } from './resumes-section';

const PHONE_PATTERN = /^[0-9+\-().\s]*$/;

@Component({
  selector: 'tf-profile-page',
  imports: [ReactiveFormsModule, TranslatePipe, AlertComponent, FieldComponent, CollectionSectionComponent, ResumesSectionComponent, FocusInvalidDirective],
  template: `
    <h1>{{ 'candidate.profile.title' | t }}</h1>
    @if (loading()) {
      <p aria-live="polite">{{ 'common.loading' | t }}</p>
    } @else {
      @if (error(); as message) {
        <tf-alert>
          {{ message }}
          @if (stale()) {
            <button type="button" (click)="load()">{{ 'candidate.reload' | t }}</button>
          }
        </tf-alert>
      }
      @if (saved()) {
        <tf-alert kind="info">{{ 'candidate.profile.saved' | t }}</tf-alert>
      }
      @if (!exists()) {
        <p>{{ 'candidate.profile.create_hint' | t }}</p>
      }
      <form [formGroup]="form" (ngSubmit)="save()" tfFocusInvalid novalidate>
        <tf-field [label]="'candidate.profile.fullName' | t" [control]="form.controls.fullName" forId="p-fullName" [serverErrors]="server()['fullName'] ?? []">
          <input id="p-fullName" formControlName="fullName" maxlength="200" autocomplete="name" />
        </tf-field>
        <tf-field [label]="'candidate.profile.headline' | t" [control]="form.controls.headline" forId="p-headline" [serverErrors]="server()['headline'] ?? []">
          <input id="p-headline" formControlName="headline" maxlength="200" />
        </tf-field>
        <tf-field [label]="'candidate.profile.summary' | t" [control]="form.controls.summary" forId="p-summary" [serverErrors]="server()['summary'] ?? []">
          <textarea id="p-summary" formControlName="summary" maxlength="3000" rows="5"></textarea>
        </tf-field>
        <tf-field [label]="'candidate.profile.phone' | t" [control]="form.controls.phone" forId="p-phone" [serverErrors]="server()['phone'] ?? []">
          <input id="p-phone" formControlName="phone" maxlength="30" autocomplete="tel" />
        </tf-field>
        <tf-field [label]="'candidate.profile.city' | t" [control]="form.controls.city" forId="p-city">
          <input id="p-city" formControlName="city" maxlength="100" autocomplete="address-level2" />
        </tf-field>
        <tf-field [label]="'candidate.profile.state' | t" [control]="form.controls.state" forId="p-state">
          <input id="p-state" formControlName="state" maxlength="100" autocomplete="address-level1" />
        </tf-field>
        <tf-field [label]="'candidate.profile.country' | t" [control]="form.controls.country" forId="p-country">
          <input id="p-country" formControlName="country" maxlength="100" autocomplete="country-name" />
        </tf-field>
        <tf-field [label]="'candidate.profile.visibility' | t" [control]="form.controls.visibility" forId="p-visibility">
          <select id="p-visibility" formControlName="visibility" aria-describedby="p-visibility-help">
            <option value="Private">{{ 'candidate.opt.Private' | t }}</option>
            <option value="VisibleToApplied">{{ 'candidate.opt.VisibleToApplied' | t }}</option>
          </select>
        </tf-field>
        <p id="p-visibility-help">{{ 'candidate.profile.visibility_help' | t }}</p>
        <button type="submit" [disabled]="busy()">{{ 'candidate.save' | t }}</button>
      </form>

      @if (exists()) {
        @for (def of collections; track def.name) {
          <tf-collection-section [def]="def" />
        }
        <tf-resumes-section />
      }
    }
  `,
})
export class ProfilePage implements OnInit {
  private readonly api = inject(CandidateProfileApi);
  protected readonly collections = COLLECTIONS;
  protected readonly loading = signal(true);
  protected readonly busy = signal(false);
  protected readonly exists = signal(false);
  protected readonly saved = signal(false);
  protected readonly stale = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly server = signal<Record<string, readonly string[]>>({});
  /** ETag do perfil carregado; devolvido em If-Match ao salvar. */
  private etag: string | null = null;

  protected readonly form = inject(FormBuilder).nonNullable.group({
    fullName: ['', [Validators.required, Validators.maxLength(200)]],
    headline: ['', Validators.maxLength(200)],
    summary: ['', Validators.maxLength(3000)],
    phone: ['', [Validators.maxLength(30), Validators.pattern(PHONE_PATTERN)]],
    city: ['', Validators.maxLength(100)],
    state: ['', Validators.maxLength(100)],
    country: ['', Validators.maxLength(100)],
    visibility: ['Private' as Visibility],
  });

  ngOnInit(): void {
    this.load();
  }

  load(): void {
    this.loading.set(true);
    this.error.set(null);
    this.stale.set(false);
    this.api.getProfile().subscribe({
      next: ({ body, etag }) => {
        this.etag = etag;
        this.exists.set(true);
        this.form.reset({
          fullName: body.fullName,
          headline: body.headline ?? '',
          summary: body.summary ?? '',
          phone: body.phone ?? '',
          city: body.city ?? '',
          state: body.state ?? '',
          country: body.country ?? '',
          visibility: body.visibility,
        });
        this.loading.set(false);
      },
      error: (error: unknown) => {
        // 404 = perfil ainda nao criado: mostra o formulario vazio (criacao sem If-Match).
        if (error instanceof ApiError && error.kind === 'not_found') {
          this.exists.set(false);
          this.etag = null;
        } else {
          this.error.set(describeError(error));
        }
        this.loading.set(false);
      },
    });
  }

  protected save(): void {
    this.form.markAllAsTouched();
    if (this.form.invalid || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.saved.set(false);
    this.server.set({});
    const v = this.form.getRawValue();
    const input: ProfileInput = {
      fullName: v.fullName.trim(),
      headline: v.headline.trim(),
      summary: v.summary,
      phone: emptyToNull(v.phone),
      city: emptyToNull(v.city),
      state: emptyToNull(v.state),
      country: emptyToNull(v.country),
      visibility: v.visibility,
    };
    this.api.saveProfile(input, this.exists() ? this.etag : null).subscribe({
      next: ({ etag }) => {
        this.etag = etag;
        this.exists.set(true);
        this.saved.set(true);
        this.busy.set(false);
      },
      error: (error: unknown) => {
        this.stale.set(isStale(error));
        this.server.set(serverFieldErrors(error));
        this.error.set(describeError(error));
        this.busy.set(false);
      },
    });
  }
}
