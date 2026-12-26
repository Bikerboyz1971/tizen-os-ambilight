# LSC 1.6.4 TEST
Base 1.6.3 installee. Video de calibration montre environ 2,75 s entre premier et dernier changement visible; cause exacte non mesuree.
- Cadence plafond inchangee (4 commandes/s); le recuperateur reduit par deux apres 4 envois sans erreur detectee et 2 s de stabilite au lieu de 50 ms pour 16 envois. Repli unitaire conserve sur erreur.
- Priorite aux groupes attendant depuis le plus longtemps, sans changer encodage, zones, sens ni cle.
- Diagnostics: groupes reellement actifs, intervalle cible et observe entre deux envois DPS61, age de trame au terme de l'envoi, duree ecriture TCP (pas latence LED), derniere reponse correlee si disponible, duree locale du test (pas mesure optique).
- Aucun changement de configuration persistee. Retour: installer 1.6.3 TEST sans desinstaller. Aucune donnee personnelle incluse.
- Validation materielle necessaire; aucun nouveau format DPS61 non teste.
