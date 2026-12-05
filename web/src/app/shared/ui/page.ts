import { Component, input } from '@angular/core';

/** Layout reutilizavel de pagina: titulo + acoes opcionais + conteudo. Sem regra de negocio. */
@Component({
  selector: 'tf-page',
  template: `
    <header class="tf-page__header">
      <h1>{{ heading() }}</h1>
      <div class="tf-page__actions"><ng-content select="[tfPageActions]" /></div>
    </header>
    <ng-content />
  `,
  styles: `
    .tf-page__header { display: flex; justify-content: space-between; align-items: center; gap: var(--space-4); flex-wrap: wrap; margin-bottom: var(--space-4); }
    .tf-page__header h1 { margin: 0; }
  `,
})
export class PageComponent {
  readonly heading = input.required<string>();
}
