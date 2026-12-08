// EXT-01 (ADR 0064): the API reference, drawn by Swagger UI from the server's own OpenAPI document. Nothing is fetched
// from anywhere else: the online validator is off, and calls go to this server only, with the reader's own token.
(function () {
  'use strict';

  const element = document.getElementById('swagger-ui');
  if (!element || !window.SwaggerUIBundle) {
    return;
  }

  window.SwaggerUIBundle({
    url: element.getAttribute('data-document'),
    domNode: element,
    validatorUrl: null,
    deepLinking: true,
    docExpansion: 'none',
    defaultModelsExpandDepth: 0,
    displayRequestDuration: true,
    persistAuthorization: false,
    tryItOutEnabled: false
  });
})();
