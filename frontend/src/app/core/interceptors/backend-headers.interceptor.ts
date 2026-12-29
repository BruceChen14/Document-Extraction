import { HttpInterceptorFn } from '@angular/common/http';

/**
 * Adds the ngrok bypass header ONLY for ngrok hosts so that other HTTPS tunnels
 * (such as Cloudflare Quick Tunnel *.trycloudflare.com) stay simple CORS requests
 * without unnecessary OPTIONS preflights.
 */
export const backendHeadersInterceptor: HttpInterceptorFn = (req, next) => {
  if (/^https?:\/\/[^/]*ngrok/i.test(req.url)) {
    const cloned = req.clone({
      setHeaders: {
        'ngrok-skip-browser-warning': 'true',
      },
    });
    return next(cloned);
  }
  return next(req);
};
