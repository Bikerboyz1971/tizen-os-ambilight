# LSC 1.6.1 TEST — cadence et réactivité
Base : branche test-lsc, commit 0796b3b445a565fae1e9a59764d6460457bf9353 (1.6.0 installée, session 3.5 et éclairage multizone constatés).
- Une commande DPS61 par lot de zones similaires, format du pont Termux, avec indices distincts de 1 à 20.
- Dernière trame disponible, priorisation par delta et attente, cache de la couleur effectivement envoyée; ni changement de capture ni changement de calibration.
- Cadence progressive atteignant au maximum 8 commandes/s (réglage FPS 4), 4 commandes/s pour le réglage historique 2. Départ prudent 4 commandes/s; ralentissement sur erreur; retour unitaire si erreur après une commande groupée. Les réglages 1.6.0 et les identifiants de paquet restent compatibles.
- Calibration individuelle conservée. Le gain dépend des couleurs présentes, du réseau et du firmware; pas de mesure de latence sur téléviseur pour cette nouvelle version. Pas de traitement inédit des bandes noires.
- Tests automatiques : vecteurs unitaires et groupés, 20 zones, validation des indices, sélection de couleurs, repli et non-famine; workflow existant de compilation et tests de contrat.
- Branche isolée test-lsc-1.6.1; aucune fusion sur main. Retour : conserver le WGT 1.6.0 (la TV peut exiger une procédure de rétrogradation; ne pas désinstaller si la clé doit être conservée).
