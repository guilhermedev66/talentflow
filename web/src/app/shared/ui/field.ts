import { Component, computed, input } from '@angular/core';
import { AbstractControl } from '@angular/forms';
import { MessageKey } from '../../core/i18n/pt-br';
import { t } from '../../core/i18n/i18n';

let nextId = 0;

/** Rotulo + conteudo projetado (input) + erro acessivel. Reskin: so estilos/tokens. */
@Component({
  selector: 'tf-field',
  template: `
    <label class="tf-field__label" [attr.for]="forId()">{{ label() }}</label>
    <ng-content />
    @if (message(); as msg) {
      <p class="tf-field__error" role="alert" [id]="forId() + '-error'">{{ msg }}</p>
    }
  `,
  styles: `
    :host { display: block; margin-bottom: var(--space-4); }
    .tf-field__label { display: block; font-weight: 600; margin-bottom: var(--space-1); }
    .tf-field__error { color: var(--color-danger); margin: var(--space-1) 0 0; font-size: var(--font-size-sm); }
  `,
})
export class FieldComponent {
  readonly label = input.required<string>();
  readonly control = input.required<AbstractControl>();
  /** id do <input> projetado (para o for/aria). */
  readonly forId = input<string>(`tf-field-${nextId++}`);
  /** Erros de servidor por campo (ValidationProblemDetails), se houver. */
  readonly serverErrors = input<readonly string[]>([]);

  protected readonly message = computed(() => {
    const control = this.control();
    if (this.serverErrors().length) return this.serverErrors()[0];
    if (!control.touched || !control.errors) return null;
    const errors = control.errors;
    if (errors['required']) return t('validation.required');
    if (errors['email']) return t('validation.email');
    if (errors['minlength']) return t('validation.minlength', { min: errors['minlength'].requiredLength });
    if (errors['maxlength']) return t('validation.maxlength', { max: errors['maxlength'].requiredLength });
    return t('error.validation' as MessageKey);
  });
}
