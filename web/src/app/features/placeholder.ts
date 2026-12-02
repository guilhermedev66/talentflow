import { Component, inject } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { TranslatePipe } from '../core/i18n/i18n';

/** Marcador das paginas de milestones futuros (ver docs/M10_SPEC.md secao 9). */
@Component({
  selector: 'tf-placeholder',
  imports: [TranslatePipe],
  template: `<h1>{{ title }}</h1><p>{{ 'common.soon' | t }}</p>`,
})
export class PlaceholderPage {
  protected readonly title = inject(ActivatedRoute).snapshot.title ?? '';
}
