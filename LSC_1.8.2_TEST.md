# LSC 1.8.2 STABILITE (TEST)
Reference: 1.6.3, commit 4bbd8b76d36d8c20505b13b015cc87e2f8826575.
Retour au moteur de rendu, capture, crypto Tuya 3.5, trames DPS61 et cadence 1.6.3.
Le mode groupe 3/6 est experimental; comme en 1.6.3, repli definitif en Precise pour la duree de vie du pilote des la premiere erreur apres commande groupee (904/905/914).
Aucun changement de firmware, identifiants de paquet, configuration sauvegardee, code de capture ou transformation RGB/HSV.
Correctifs limites :
- reprise de la serialisation de la connexion (un seul proprietaire de socket; pause de 1s entre pilotes successifs);
- la reconnexion garde le backoff 1-15s de 1.6.3, heartbeat 9s; aucune reponse obligatoire, aucun DP_QUERY supplementaire;
- le compteur 914 ne revient a zero qu'apres 30s de session sans rupture, pas au seul handshake; 5s de pause, 60s apres 3 echecs; les boutons de test ne contournent pas la pause;
- delai handshake borne, erreurs reseau mieux comptees; trame capturee depuis >2s ignoree;
- diagnostics cumulables pendant la vie du pilote: sessions, duree courante et record, derniere coupure, repli effectif, prochaine reprise; stockage RAM seulement, remis a zero si pilote remplace.
Les nouvelles commandes de test ne detruisent pas une connexion saine. Les modes Rapide/Equilibre restent disponibles, mais apres un repli, le rendu individuel peut etre plus lent. La cause materielle des resets TCP reste inconnue; aucune garantie de zero interruption.
Tests: protocole et contrats, rendu U, groupes, wire vectors, loopback sans ACK / refus, resets TCP repetes, couleurs recentes, cooldown 914 et remplacement du pilote.
La validation sur TV et boitier reel est indispensable. Aucun identifiant personnel ni cle locale n'est inclus.
