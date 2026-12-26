# Ambilight LSC 1.6.7 TEST
Base exacte 1.6.6 TEST. Aucun changement de capture, protocole cryptographique, horloge de lissage, gains, identifiants, UI hors sélecteur de mode.
- Rapide reste 3 groupes et 250 ms, sans augmentation automatique.
- Turbo (TEST) : 3 groupes, 250 → 200 → 167 ms minimum, deux paliers d'au moins 10 s et 12 écritures réussies (pas des ACK).
- Le premier défaut de transport ou rejet protocolaire suspend Turbo pour le worker courant ; cooldown et reconnexion 1.6.6 ; rejet explicite du format groupé conserve le repli précis.
- Réactivation : changer de mode et revenir à Turbo. Un redémarrage du service repart à 250 ms.
- Compatibilité : maxFps=7 est le choix Turbo interne ; sauvegarde maxFps=5 dans le fichier principal et opt-in non secret dans le sidecar de gains. La 1.6.6 relit Rapide, sans ressaisie de clé si les données de l'application sont préservées.
- 3 groupes à 167 ms : cycle théorique 501 ms quand tous les côtés changent ; ni mesure physique ni promesse de latence. La cadence réelle dépend de la capture, du réseau et du contrôleur.
- Ne pas désinstaller l'application si une mise à jour est possible. Garder la 1.6.6 pour retour arrière. Tester 1.6.6 puis Turbo 1.6.7 pendant 10 minutes ; en cas de gel, repasser à Rapide et relever les diagnostics.
