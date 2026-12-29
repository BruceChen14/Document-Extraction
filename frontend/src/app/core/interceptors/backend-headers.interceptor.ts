import { HttpInterceptorFn } from '@angular/common/http';

/**
 * Adds headers required when tunneling a local PC backend over ngrok
 * (prevents ngrok's HTML interstitial page from breaking JSON API calls).
 */
export const backendHeadersInterceptor: HttpInterceptorFn = (req, next) => {
  if (/^https?:\/\//i.test(req.url) && !/^https?:\/\/(localhost|127\.0\.0\.1)(:|\/|$)/i.test(req.url)) {
    const cloned = req.clone({
      setHeaders: {
        'ngrok-skip-browser-warning': 'true',
      },
    });
    return next(cloned);
  }
  return next(req);
};
