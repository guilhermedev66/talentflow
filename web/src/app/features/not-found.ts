import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { TranslatePipe } from '../core/i18n/i18n';

@Component({
  selector: 'tf-not-found',
  imports: [RouterLink, TranslatePipe],
  template: `
    <h1>{{ 'notfound.title' | t }}</h1>
    <p>{{ 'notfound.text' | t }}</p>
    <a routerLink="/vagas">{{ 'notfound.back' | t }}</a>
  `,
})
export class NotFoundPage {}
