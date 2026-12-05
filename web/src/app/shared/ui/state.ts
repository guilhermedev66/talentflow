import { Component, input } from '@angular/core';

/**
 * Estado de uma regiao assincrona: loading | empty | error | success.
 * So apresentacao: recebe `kind` e a mensagem projetada; nao conhece API nem regras.
 * Reskin: trocar o template/estilos mantendo os inputs e os atributos ARIA.
 */
@Component({
  selector: 'tf-state',
  template: `
    <div
      class="tf-state"
      [class.tf-state--error]="kind() === 'error'"
      [class.tf-state--success]="kind() === 'success'"
      [attr.role]="kind() === 'error' ? 'alert' : 'status'"
      [attr.aria-live]="kind() === 'error' ? 'assertive' : 'polite'"
      [attr.aria-busy]="kind() === 'loading'"
    >
      <ng-content />
    </div>
  `,
  styles: `
    .tf-state { padding: var(--space-4); border-radius: var(--radius-md); color: var(--color-text-muted); background: var(--color-surface-alt); margin-bottom: var(--space-4); }
    .tf-state--error { color: var(--color-danger); background: var(--color-danger-bg); border: var(--border-width) solid var(--color-danger); }
    .tf-state--success { color: var(--color-success); background: var(--color-success-bg); border: var(--border-width) solid var(--color-success); }
  `,
})
export class StateComponent {
  readonly kind = input.required<'loading' | 'empty' | 'error' | 'success'>();
}
