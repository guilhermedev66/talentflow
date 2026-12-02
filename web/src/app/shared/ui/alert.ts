import { Component, input } from '@angular/core';

@Component({
  selector: 'tf-alert',
  template: `<div class="tf-alert" [class.tf-alert--info]="kind() === 'info'" role="alert"><ng-content /></div>`,
  styles: `
    .tf-alert { border: 1px solid var(--color-danger); color: var(--color-danger); background: var(--color-danger-bg);
      padding: var(--space-3) var(--space-4); border-radius: var(--radius-md); margin-bottom: var(--space-4); }
    .tf-alert--info { border-color: var(--color-primary); color: var(--color-text); background: var(--color-surface-alt); }
  `,
})
export class AlertComponent {
  readonly kind = input<'error' | 'info'>('error');
}
