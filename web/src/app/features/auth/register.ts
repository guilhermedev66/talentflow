import { Component, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { AuthApi } from '../../api/auth.api';
import { ApiError } from '../../core/http/api-error';
import { errorMessage } from '../../core/http/error-message';
import { TranslatePipe } from '../../core/i18n/i18n';
import { emailValidators, passwordValidators } from '../../shared/validators';
import { AlertComponent } from '../../shared/ui/alert';
import { FieldComponent } from '../../shared/ui/field';
import { FocusInvalidDirective } from '../../shared/ui/focus-invalid';

@Component({
  selector: 'tf-register',
  imports: [ReactiveFormsModule, TranslatePipe, AlertComponent, FieldComponent, FocusInvalidDirective],
  template: `
    <h1>{{ 'auth.register.title' | t }}</h1>
    @if (done()) {
      <tf-alert kind="info">{{ 'auth.register.done' | t }}</tf-alert>
    } @else {
      @if (error(); as message) {
        <tf-alert>{{ message }}</tf-alert>
      }
      <form [formGroup]="form" (ngSubmit)="submit()" tfFocusInvalid novalidate>
        <tf-field [label]="'auth.displayName' | t" [control]="form.controls.displayName" forId="name"
          [serverErrors]="server()['displayName'] ?? []">
          <input id="name" autocomplete="name" formControlName="displayName" />
        </tf-field>
        <tf-field [label]="'auth.email' | t" [control]="form.controls.email" forId="email"
          [serverErrors]="server()['email'] ?? []">
          <input id="email" type="email" autocomplete="email" formControlName="email" />
        </tf-field>
        <tf-field [label]="'auth.password' | t" [control]="form.controls.password" forId="password"
          [serverErrors]="server()['password'] ?? []">
          <input id="password" type="password" autocomplete="new-password" formControlName="password" />
        </tf-field>
        <button type="submit" [disabled]="busy()">{{ 'auth.register.submit' | t }}</button>
      </form>
    }
  `,
})
export class RegisterPage {
  private readonly api = inject(AuthApi);
  protected readonly busy = signal(false);
  protected readonly done = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly server = signal<Record<string, readonly string[]>>({});
  protected readonly form = inject(FormBuilder).nonNullable.group({
    displayName: ['', [Validators.required, Validators.maxLength(120)]],
    email: ['', emailValidators],
    password: ['', passwordValidators],
  });

  protected submit(): void {
    this.form.markAllAsTouched();
    if (this.form.invalid || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.server.set({});
    this.api.register(this.form.getRawValue()).subscribe({
      next: () => this.done.set(true),
      error: (error: unknown) => {
        if (error instanceof ApiError) {
          // Chaves do ASP.NET vem em PascalCase ou camelCase: normaliza para camelCase.
          const mapped: Record<string, readonly string[]> = {};
          for (const [field, messages] of Object.entries(error.fieldErrors)) {
            mapped[field.charAt(0).toLowerCase() + field.slice(1)] = messages;
          }
          this.server.set(mapped);
        }
        this.error.set(errorMessage(error));
        this.busy.set(false);
      },
    });
  }
}
