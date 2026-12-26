# 1.7.7 TEST – Rapide 3, priorité au côté le plus en retard
Base exacte : 1.6.3, commit 4bbd8b76d36d8c20505b13b015cc87e2f8826575.
Seul changement fonctionnel : en Rapide 3, sélection du groupe en attente depuis le plus de cycles, puis plus grande variation en cas d’égalité. Aucun nouveau mode. Précis, Équilibré et repli individuel inchangés.
Capture, lissage, seuil, géométrie, sens, conversion RGB HSV, saturation, luminosité, calibration, boîte aux lettres dernière image, chiffrement et transport totalement inchangés. Cadence maximum 4 commandes DPS/s inchangée.
Simulation : trois groupes constamment éligibles, un côté dominant : objectif maximum 3 créneaux au lieu d’au moins 8 auparavant (soit environ 0,75 s contre 2 s au plafond de cadence, hors capture, réseau, traitement du boîtier et ralentissements). Ce n’est pas une mesure de la latence physique.
Tests : simulation de famine de groupe, couleur inchangée par la sélection, tests existants de géométrie, transport chiffré sans ACK, repli sur rejet et reconnexion. 
Réglages : Rapide · 3, conserver sens anti-horaire et tous les autres paramètres de votre 1.6.3. Si problème revenir au WGT 1.6.3.
