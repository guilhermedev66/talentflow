import { FocusInvalidDirective } from '../../../shared/ui/focus-invalid';
import { Component, OnInit, inject, input, signal } from '@angular/core';
import { FormControl, FormGroup, ReactiveFormsModule, ValidatorFn, Validators } from '@angular/forms';
import { CandidateProfileApi, CollectionItem } from '../../../api/candidate-profile.api';
import { TranslatePipe, t } from '../../../core/i18n/i18n';
import { AlertComponent } from '../../../shared/ui/alert';
import { FieldComponent } from '../../../shared/ui/field';
import { dateOrderValidator, describeError, emptyToNull, formatDate, httpUrlValidator, label, notFutureValidator, serverFieldErrors } from '../candidate-util';
import { CollectionDef } from './collections.config';

let uid = 0;

/** Secao generica (formacao, experiencia, certificacoes, skills, idiomas, links) dirigida por `CollectionDef`. */
@Component({
  selector: 'tf-collection-section',
  imports: [ReactiveFormsModule, TranslatePipe, AlertComponent, FieldComponent, FocusInvalidDirective],
  template: `
    <section [attr.aria-labelledby]="uid + '-h'">
      <h2 [id]="uid + '-h'">{{ def().title | t }} ({{ items().length }}/{{ def().max }})</h2>
      @if (error(); as message) {
        <tf-alert>{{ message }}</tf-alert>
      }
      @if (loading()) {
        <p aria-live="polite">{{ 'common.loading' | t }}</p>
      } @else {
        @if (items().length === 0) {
          <p>{{ 'candidate.empty' | t }}</p>
        }
        <ul class="tf-list">
          @for (item of items(); track item.id) {
            <li>
              <!-- texto puro: somente interpolacao -->
              @for (f of def().fields; track f.key) {
                @if (display(item, f.key, f.type); as text) {
                  <span><strong>{{ f.label | t }}:</strong> {{ text }}</span>
                }
              }
              <span class="tf-actions">
                <button type="button" (click)="edit(item)">{{ 'candidate.edit' | t }}</button>
                <button type="button" (click)="remove(item)">{{ 'candidate.remove' | t }}</button>
              </span>
            </li>
          }
        </ul>
        @if (items().length < def().max || editingId()) {
          <form [formGroup]="form" (ngSubmit)="submit()" tfFocusInvalid novalidate>
            @for (f of def().fields; track f.key) {
              <tf-field [label]="f.label | t" [control]="form.controls[f.key]" [forId]="uid + '-' + f.key" [serverErrors]="server()[f.key] ?? []">
                @switch (f.type) {
                  @case ('textarea') {
                    <textarea [id]="uid + '-' + f.key" [formControlName]="f.key" [attr.maxlength]="f.max" rows="3"></textarea>
                  }
                  @case ('select') {
                    <select [id]="uid + '-' + f.key" [formControlName]="f.key">
                      <option value=""></option>
                      @for (o of f.options; track o) {
                        <option [value]="o">{{ optionLabel(o) }}</option>
                      }
                    </select>
                  }
                  @case ('date') {
                    <input [id]="uid + '-' + f.key" type="date" [formControlName]="f.key" />
                  }
                  @case ('url') {
                    <input [id]="uid + '-' + f.key" type="url" [formControlName]="f.key" [attr.maxlength]="f.max" />
                  }
                  @default {
                    <input [id]="uid + '-' + f.key" type="text" [formControlName]="f.key" [attr.maxlength]="f.max" />
                  }
                }
              </tf-field>
            }
            @if (form.errors?.['dateOrder']) {
              <p role="alert" class="tf-error">{{ 'candidate.err.dateOrder' | t }}</p>
            }
            <button type="submit" [disabled]="busy()">{{ (editingId() ? 'candidate.save' : 'candidate.add') | t }}</button>
            @if (editingId()) {
              <button type="button" (click)="cancel()">{{ 'candidate.cancel' | t }}</button>
            }
          </form>
        }
      }
    </section>
  `,
  styles: `
    .tf-actions { display: flex; gap: var(--space-2); margin-top: var(--space-1); }
    .tf-error { color: var(--color-danger); }
  `,
})
export class CollectionSectionComponent implements OnInit {
  readonly def = input.required<CollectionDef>();
  private readonly api = inject(CandidateProfileApi);
  protected readonly uid = `sec-${uid++}`;
  protected readonly items = signal<CollectionItem[]>([]);
  protected readonly loading = signal(true);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly server = signal<Record<string, readonly string[]>>({});
  protected readonly editingId = signal<string | null>(null);
  protected form = new FormGroup<Record<string, FormControl<string>>>({});

  ngOnInit(): void {
    this.form = this.buildForm();
    this.api.list(this.def().name).subscribe({
      next: (list) => {
        this.items.set(list);
        this.loading.set(false);
      },
      error: (error: unknown) => {
        this.error.set(describeError(error));
        this.loading.set(false);
      },
    });
  }

  /** Validacao do cliente espelha o backend (limites, obrigatorios, http/https, datas); o servidor segue sendo a autoridade. */
  buildForm(): FormGroup<Record<string, FormControl<string>>> {
    const def = this.def();
    const controls: Record<string, FormControl<string>> = {};
    for (const f of def.fields) {
      const validators: ValidatorFn[] = [];
      if (f.required) validators.push(Validators.required);
      if (f.max) validators.push(Validators.maxLength(f.max));
      if (f.type === 'url') validators.push(httpUrlValidator());
      if (f.noFuture) validators.push(notFutureValidator());
      controls[f.key] = new FormControl('', { nonNullable: true, validators });
    }
    return new FormGroup(controls, def.dateOrder ? { validators: [dateOrderValidator(def.dateOrder[0], def.dateOrder[1])] } : {});
  }

  protected optionLabel(option: string): string {
    return label(`candidate.opt.${option}`, option);
  }

  protected display(item: CollectionItem, key: string, type: string): string {
    const value = item[key];
    if (value === null || value === undefined || value === '') return '';
    const text = String(value);
    if (type === 'date') return formatDate(text);
    return key === 'level' || key === 'type' ? label(`candidate.opt.${text}`, text) : text;
  }

  protected edit(item: CollectionItem): void {
    const values: Record<string, string> = {};
    for (const f of this.def().fields) values[f.key] = item[f.key] == null ? '' : String(item[f.key]);
    this.form.reset(values);
    this.editingId.set(item.id);
    this.error.set(null);
  }

  protected cancel(): void {
    this.editingId.set(null);
    this.form.reset();
    this.server.set({});
  }

  protected submit(): void {
    this.form.markAllAsTouched();
    if (this.form.invalid || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.server.set({});
    const body: Record<string, unknown> = {};
    const raw = this.form.getRawValue();
    for (const f of this.def().fields) body[f.key] = emptyToNull(raw[f.key]);
    const id = this.editingId();
    const call = id ? this.api.update(this.def().name, id, body) : this.api.create(this.def().name, body);
    call.subscribe({
      next: (saved) => {
        this.items.update((list) => (id ? list.map((i) => (i.id === id ? saved : i)) : [...list, saved]));
        this.cancel();
        this.busy.set(false);
      },
      error: (error: unknown) => {
        this.server.set(serverFieldErrors(error));
        this.error.set(describeError(error));
        this.busy.set(false);
      },
    });
  }

  protected remove(item: CollectionItem): void {
    if (!window.confirm(t('candidate.confirm_remove'))) return;
    this.error.set(null);
    this.api.remove(this.def().name, item.id).subscribe({
      next: () => this.items.update((list) => list.filter((i) => i.id !== item.id)),
      error: (error: unknown) => this.error.set(describeError(error)),
    });
  }
}
