# LSC 1.6.3 TEST
Base 1.6.2 effectivement testee: connexion, calibration U et synchronisation fonctionnelles mais lent renouvellement des couleurs. Aucun changement de capture, d'IP, de cle, d'identifiants de paquet ou de calibration.
- Precis: unitaire 20 zones, identique au chemin 1.6.2 (hors interface).
- Equilibre: 6 groupes, deux par cote; Rapide: 3 groupes, un par cote. Chaque commande transporte un HSV moyen sur les indices physiques du groupe; ce format est experimental sur le boitier. Le plafond reste 4 commandes/s, aucun envoi groupe automatique apres installation si ancien FPS 2 ou 4. Choisir le mode explicitement.
- Mode memorise avec valeurs 5=Rapide et 6=Equilibre dans champ maxFps existant; tous les autres conservent le chemin unitaire. Pas de nouveau champ de configuration pouvant invalider une retrogradation 1.6.2. Les modes ne changent PAS la cadence. Si erreur de protocole ou connexion apres commande groupee, retour Precise pour la duree de vie du pilote, affiche dans la ligne LSC; selectionner Precis manuellement si le firmware ignore sans erreur les groupes. Pour reessayer, changer de mode.
- Correction: Tester connexion n'enregistre plus autoActivate=false lors de l'application de reglages non sauvegardes. L'option Auto TV reste celle choisie.
- Tests: mapping 3/6 groupes, perte de details attendue, wire vectors, boucle TCP simulee sans ACK, limite de cadence et refus -> repli, tests 1.6.2 inchanges dans la partie unitaire. Validation sur boitier reel indispensable.
- Aucune cle ou donnee personnelle publiee. Branche TEST separee.
