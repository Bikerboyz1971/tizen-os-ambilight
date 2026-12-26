# LSC 1.6.5 TEST
Base 1.6.4 testee sur Samsung: calibration plus rapide, puis perte TCP (905), repli unitaire et reconnexion manuelle. Cause materielle non confirmee.
- Modes groupes plafonnes a 334 ms (env. 3 commandes/s); en cas de perte TCP, nouvelle session conservant le mode choisi, cooldown a 500 ms minimum pendant 60 s puis retour adaptatif. Les rejets explicites restent en repli unitaire. Pas de hausse du debit ni de nouveau format DPS61.
- Trames recentes apres remise sous tension, abandon de trames de plus de 1,5 s; changements RGB forts sans attendre variation de luminance globale. Couleurs groupees avec poids chromatique borne x2.
- Gains gauche / haut / droite 0..200 %, 100 neutre. Limite physique de commande 1000/1000; calibration utilise les memes gains. Enregistrement dans sidecar sans cle ni adresse; fichier de connexion strictement compatible avec 1.6.4.
- Interface LSC compacte, telecommande et boutons conserves.
- Limites : gains ne creent pas de LED en bas; 3 groupes = perte de detail; les tests TCP simules ne certifient pas le firmware reel; pas de garantie de reconnexion si le boitier reste indisponible. Retour 1.6.4 installable sans supprimer application; gains ignores par version ancienne.
