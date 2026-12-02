import { MessageKey } from '../../../core/i18n/pt-br';
import { CollectionName } from '../../../api/candidate-profile.api';

export interface FieldDef {
  key: string;
  label: MessageKey;
  type: 'text' | 'date' | 'textarea' | 'url' | 'select';
  required?: boolean;
  max?: number;
  options?: readonly string[];
  /** datas de inicio/fim/emissao nao podem estar no futuro (regra do backend para formacao/experiencia). */
  noFuture?: boolean;
}

export interface CollectionDef {
  name: CollectionName;
  title: MessageKey;
  /** limite por perfil (backend responde 409 acima disso). */
  max: number;
  fields: readonly FieldDef[];
  /** par [inicio, fim] cuja ordem e validada (fim >= inicio). */
  dateOrder?: readonly [string, string];
}

/** Limites e campos alinhados a docs/API_CONTRACTS.md (M2 "Child collections"). */
export const COLLECTIONS: readonly CollectionDef[] = [
  {
    name: 'education',
    title: 'candidate.sec.education',
    max: 20,
    dateOrder: ['startDate', 'endDate'],
    fields: [
      { key: 'institution', label: 'candidate.f.institution', type: 'text', required: true, max: 200 },
      { key: 'degree', label: 'candidate.f.degree', type: 'text', required: true, max: 200 },
      { key: 'fieldOfStudy', label: 'candidate.f.fieldOfStudy', type: 'text', max: 200 },
      { key: 'startDate', label: 'candidate.f.startDate', type: 'date', required: true, noFuture: true },
      { key: 'endDate', label: 'candidate.f.endDate', type: 'date', noFuture: true },
      { key: 'description', label: 'candidate.f.description', type: 'textarea', max: 2000 },
    ],
  },
  {
    name: 'experiences',
    title: 'candidate.sec.experiences',
    max: 30,
    dateOrder: ['startDate', 'endDate'],
    fields: [
      { key: 'company', label: 'candidate.f.company', type: 'text', required: true, max: 200 },
      { key: 'title', label: 'candidate.f.title', type: 'text', required: true, max: 200 },
      { key: 'location', label: 'candidate.f.location', type: 'text', max: 100 },
      { key: 'startDate', label: 'candidate.f.startDate', type: 'date', required: true, noFuture: true },
      { key: 'endDate', label: 'candidate.f.endDateCurrent', type: 'date', noFuture: true },
      { key: 'description', label: 'candidate.f.description', type: 'textarea', max: 2000 },
    ],
  },
  {
    name: 'certifications',
    title: 'candidate.sec.certifications',
    max: 30,
    dateOrder: ['issuedOn', 'expiresOn'],
    fields: [
      { key: 'name', label: 'candidate.f.certName', type: 'text', required: true, max: 200 },
      { key: 'issuer', label: 'candidate.f.issuer', type: 'text', required: true, max: 200 },
      { key: 'issuedOn', label: 'candidate.f.issuedOn', type: 'date', required: true },
      { key: 'expiresOn', label: 'candidate.f.expiresOn', type: 'date' },
      { key: 'credentialUrl', label: 'candidate.f.credentialUrl', type: 'url', max: 2048 },
    ],
  },
  {
    name: 'skills',
    title: 'candidate.sec.skills',
    max: 50,
    fields: [{ key: 'name', label: 'candidate.f.skill', type: 'text', required: true, max: 80 }],
  },
  {
    name: 'languages',
    title: 'candidate.sec.languages',
    max: 15,
    fields: [
      { key: 'language', label: 'candidate.f.language', type: 'text', required: true, max: 80 },
      { key: 'level', label: 'candidate.f.level', type: 'select', required: true, options: ['Basic', 'Intermediate', 'Advanced', 'Fluent', 'Native'] },
    ],
  },
  {
    name: 'links',
    title: 'candidate.sec.links',
    max: 10,
    fields: [
      { key: 'type', label: 'candidate.f.linkType', type: 'select', required: true, options: ['LinkedIn', 'GitHub', 'Portfolio', 'Website', 'Other'] },
      { key: 'url', label: 'candidate.f.url', type: 'url', required: true, max: 2048 },
    ],
  },
];
