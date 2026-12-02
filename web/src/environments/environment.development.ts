// Em dev o `ng serve` encaminha /api para a API local via proxy.conf.json (mesma origem, sem CORS).
export const environment = {
  production: false,
  apiBaseUrl: '/api',
};
