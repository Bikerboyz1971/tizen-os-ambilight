# 1.7.10 TEST — supervision IPC inspirée de Gemini
Base : 1.7.9 TEST (issue de la 1.6.3).
- Conserve intégralement le transport Tuya 3.5, les modes couleurs et le moteur de capture de 1.7.9.
- Réutilise le poll de statut visible (aucune minuterie de fond supplémentaire).
- Port IPC réellement absent (NotFoundError) pendant 4 s d'observations consécutives : AppControl ensure-running.
- Sur service existant, ensure-running ne fait que recréer le port manquant : aucune relance de capture ni de TCP. Sur service arrêté, le lancement démarre le service normalement.
- Trois tentatives espacées (10 puis 20 s), protection contre les appels simultanés, timeout de lancement 8 s, réarmement après 10 s de réponses stables.
- Pause explicite respectée tant que le lanceur reste ouvert. Bouton Start manuel conservé. Pas de relance si le port existe mais ne répond pas, ni si Tizen refuse l'accès.
- Ne pas copier auto-restart/background-support/background-category sans validation sur ce modèle Samsung. Une fois le lanceur fermé, la reconnexion TCP reste gérée par 1.7.9, mais le watchdog IPC du lanceur n'est plus actif.
- Les sept tests de politique de relance s'ajoutent aux tests existants. Validation TV physique indispensable. Retour à 1.6.3.
