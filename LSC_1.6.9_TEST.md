# Ambilight LSC 1.6.9 TEST
Base exacte 1.6.8. Modes existants conserves. Nouveau Turbo+ (3 groupes), opt-in:
- Paliers 250, 200, 182, 167, 143 ms (4, 5, ~5,5, ~6, ~7 cmd/s). Paliers 4/5: 10 s et 12 envois; 5 vers 5,5: 20 s et 16 envois; 6 et 7 exigent des reponses Tuya correlees recentes. En cas de perte de feedback a vitesse elevee, nouvelle session limitee a 5/s; rejet ou perte TCP, protection existante.
- En Turbo+ seulement: seuil de changement borne a 6, coupures fortes sans lissage plus tot, lissage de transition de scene reduit a 20 ms sans modifier le reglage sauvegarde.
- Calibration Turbo+ ne depasse jamais le rythme deja etabli, plafond 5/s. Maintien du motif 2 s apres les envois groupes (6 s maximum) puis nouvelle session et reprise live comme 1.6.8.
- Le mode 8 interne s'enregistre en maxFps=5 et turbo=true + turboPlus=true dans le sidecar: 1.6.8 relit Turbo standard. Cle locale et gains restent intacts si mise a jour en place. Aucun changement de format DPS61, capture, orientation ou luminosite.
- Temporalite theorique 3 groupes: 546 ms au palier 182 ms, 429 ms au palier 143 ms; la latence reelle depend du controleur et des captures. Les ACK ne prouvent pas le rendu LED. Essai physique indispensable; garder Turbo standard en secours.
