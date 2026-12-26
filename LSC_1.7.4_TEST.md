# Ambilight LSC 1.7.4 TEST — base 1.6.3 validée par l'utilisateur
- Base Git : 4bbd8b76d36d8c20505b13b015cc87e2f8826575.
- Précis, Équilibre et Rapide : même conversion RGB/HSV, interpolation, moyenne, calibration et seuils que 1.6.3. Sens et clé enregistrés conservés.
- Turbo (valeur 7 ou ancienne 8) : 20 segments précis, groupés seulement si RGB identiques, priorité existante, coupure chromatique directe pour delta >=64. Pas de hausse de cadence TCP : 250 ms minimum. Sur erreur groupée, repli unitaire et reprise adaptative comme 1.6.3.
- Test de connexion sur session active sans destruction de socket ; arrêt d'un connect en cours ; vidage des trames RX déjà en tampon ; abandon de la couleur du test dès la reprise.
- Aucun changement des formats Tuya, de la capture, des réglages de couleur de la 1.6.3, ni des autres sorties.
- Tests : loopback chiffré sans ACK, rejet et reconnexion (existants), Turbo couleurs jaune/bleu/vert et couverture des 20 zones, test connexion sans interruption. Le support réel du groupage et la stabilité physique restent à vérifier.
- Retour : réinstaller le WGT 1.6.3, conserver ses réglages d'origine ; si mode Turbo enregistré, rechoisir le mode de la 1.6.3.
