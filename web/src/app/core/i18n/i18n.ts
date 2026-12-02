import { Pipe, PipeTransform } from '@angular/core';
import { MessageKey, PT_BR } from './pt-br';

export function t(key: MessageKey, params: Record<string, string | number> = {}): string {
  return PT_BR[key].replace(/\{(\w+)\}/g, (_, name: string) => String(params[name] ?? `{${name}}`));
}

/** `{{ 'jobs.title' | t }}` */
@Pipe({ name: 't' })
export class TranslatePipe implements PipeTransform {
  transform(key: MessageKey, params?: Record<string, string | number>): string {
    return t(key, params);
  }
}
