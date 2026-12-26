# LSC 1.6.6 TEST - vitesse et reconnexion

Base : dépôt TEST 1.6.4 vérifié, complété par les sources 1.6.5 (gains par côté,
trame fraîche et corrections de transport), et NON par une modification du WGT binaire.
- Rapide (3 groupes) et Équilibre (6 groupes) : intervalle cible 250 ms, environ
  4 commandes/s ; 3 groupes peuvent être rafraîchis en environ 750 ms si les
  couleurs varient et la connexion est saine. Ce n'est pas une mesure sur TV.
- TCP 905 : garder les groupes, renégocier la session, récupérer à 500 ms pendant
  au moins 8 s après la première perte ; 16 s / 30 s si pertes répétées.
  Retour adaptatif à 250 ms après plusieurs écritures sans erreur. Pas d'ACK
  par commande imposé, car le firmware réel peut ne pas répondre.
- Heartbeat 0x09 espacé comme les commandes de rendu pour limiter les rafales.
  Keepalive TCP facultatif. En cas de rejet explicite de la charge 904, repli
  unitaire maintenu ; le 914 conserve son verrouillage de sécurité.
- Dernière capture disponible, filtrage des trames périmées, lissage et réglage
  des gains conservés ; aucune nouvelle donnée de connexion demandée.
- Tests : vecteurs et boucle TCP simulée, contrôles de version et de provenance
  du WGT par Actions. Aucun test matériel chez l'utilisateur.
- Si le firmware LSC limite réellement la cadence, un délai inférieur est
  impossible à promettre. Ne pas dépasser 4 commandes/s sans essai instrumenté.
- Retour : réinstaller le WGT 1.6.4 déjà conservé, sans supprimer l'application
  si le gestionnaire permet la mise à jour descendante. Ne pas réinitialiser
  le contrôleur ni ressaisir la clé si elle est conservée.
