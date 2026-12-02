import { Component, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule } from '@angular/forms';
import { AuthApi } from '../../api/auth.api';
import { errorMessage } from '../../core/http/error-message';
import { TranslatePipe } from '../../core/i18n/i18n';
import { emailValidators } from '../../shared/validators';
import { AlertComponent } from '../../shared/ui/alert';
import { FieldComponent } from '../../shared/ui/field';
import { FocusInvalidDirective } from '../../shared/ui/focus-invalid';

/** Reenvio de confirmacao: a resposta e sempre 202; a UI mostra SEMPRE o mesmo texto (sem enumerar contas). */
@Component({
  selector: 'tf-resend-confirmation',
  imports: [ReactiveFormsModule, TranslatePipe, AlertComponent, FieldComponent, FocusInvalidDirective],
  template: `
    <section aria-labelledby="resend-title">
      <h2 id="resend-title">{{ 'auth.resend.title' | t }}</h2>
      @if (sent()) {
        <tf-alert kind="info">{{ 'auth.resend.sent' | t }}</tf-alert>
      } @else {
        @if (error(); as message) {
          <tf-alert>{{ message }}</tf-alert>
        }
        <form [formGroup]="form" (ngSubmit)="submit()" tfFocusInvalid novalidate>
          <tf-field [label]="'auth.email' | t" [control]="form.controls.email" forId="resend-email">
            <input id="resend-email" type="email" autocomplete="email" formControlName="email" />
          </tf-field>
          <button type="submit" [disabled]="busy()">{{ 'auth.resend.submit' | t }}</button>
        </form>
      }
    </section>
  `,
})
export class ResendConfirmationComponent {
  private readonly api = inject(AuthApi);
  protected readonly busy = signal(false);
  protected readonly sent = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly form = inject(FormBuilder).nonNullable.group({ email: ['', emailValidators] });

  protected submit(): void {
    this.form.markAllAsTouched();
    if (this.form.invalid || this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.api.resendConfirmation(this.form.controls.email.value.trim()).subscribe({
      next: () => this.sent.set(true),
      error: (error: unknown) => {
        this.error.set(errorMessage(error));
        this.busy.set(false);
      },
    });
  }
}

@Component({
  selector: 'tf-resend-confirmation-page',
  imports: [ResendConfirmationComponent],
  template: `<tf-resend-confirmation />`,
})
export class ResendConfirmationPage {}
