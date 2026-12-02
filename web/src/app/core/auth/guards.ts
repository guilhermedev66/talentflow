import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { AuthService } from './auth.service';
import { OrgContext } from './org-context';

/** Exige sessao. Autorizacao REAL e sempre do servidor; o guard so evita telas inuteis. */
export const authGuard: CanActivateFn = (_route, state) => {
  const auth = inject(AuthService);
  if (auth.isAuthenticated()) return true;
  return inject(Router).createUrlTree(['/entrar'], { queryParams: { retorno: state.url.split('#')[0] } });
};

/** Portal do candidato: role global Candidate. */
export const candidateGuard: CanActivateFn = () => {
  const auth = inject(AuthService);
  return auth.isCandidate() || inject(Router).createUrlTree(['/']);
};

/** Portal da organizacao: `/org/:orgId/...` exige membership ativa; `data.orgRoles` restringe o papel. */
export const orgGuard: CanActivateFn = async (route) => {
  const org = inject(OrgContext);
  const router = inject(Router);
  const orgId = route.paramMap.get('orgId');
  const allowed = (route.data['orgRoles'] as string[] | undefined) ?? ['OrganizationAdmin', 'Recruiter'];
  if (!orgId) return router.createUrlTree(['/org']);
  const role = await org.roleIn(orgId);
  return role !== null && allowed.includes(role) ? true : router.createUrlTree(['/org']);
};
