import { Validators } from '@angular/forms';

/** Limites alinhados a docs/API_CONTRACTS.md (backend e a fonte da verdade; o front so antecipa). */
export const PASSWORD_MIN = 10;
export const PASSWORD_MAX = 128;
export const emailValidators = [Validators.required, Validators.email, Validators.maxLength(254)];
export const passwordValidators = [Validators.required, Validators.minLength(PASSWORD_MIN), Validators.maxLength(PASSWORD_MAX)];
