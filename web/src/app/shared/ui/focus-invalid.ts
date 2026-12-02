import { Directive, ElementRef, inject } from '@angular/core';

/** No submit, move o foco para o primeiro campo invalido do formulario (a11y). Aditivo: nao altera o DOM. */
@Directive({
  selector: 'form[tfFocusInvalid]',
  host: { '(submit)': 'focusFirstInvalid()' },
})
export class FocusInvalidDirective {
  private readonly form = inject<ElementRef<HTMLFormElement>>(ElementRef);

  protected focusFirstInvalid(): void {
    // Espera o Angular marcar os controles (markAllAsTouched/ng-invalid) antes de procurar.
    setTimeout(() => {
      const first = this.form.nativeElement.querySelector<HTMLElement>(
        'input.ng-invalid, select.ng-invalid, textarea.ng-invalid',
      );
      first?.focus();
    });
  }
}
