-- The Trialmaster's unique drops: Temptation Step moved to the trial's own rewards, Ixchel's Temptation joined the pool.

DELETE FROM drop_boss_pools
WHERE boss_id = 'Metadata/Monsters/LeagueUltimatum/TrialMaster/TrialMasterBoss'
  AND pool_group = 'guaranteed_unique';

INSERT INTO drop_boss_pools
    (boss_id, pool_group, item_id, item_kind, weight_or_chance, min_count, max_count, uber_only, enabled, confidence, source, notes)
VALUES
    ('Metadata/Monsters/LeagueUltimatum/TrialMaster/TrialMasterBoss', 'guaranteed_unique', 'Ixchel''s Temptation', 'unique', 40.0, 1, 1, 0, 1, 'estimated', 'poewiki The Trialmaster', 'Trialmaster'),
    ('Metadata/Monsters/LeagueUltimatum/TrialMaster/TrialMasterBoss', 'guaranteed_unique', 'Glimpse of Chaos', 'unique', 40.0, 1, 1, 0, 1, 'estimated', 'poewiki The Trialmaster', 'Trialmaster'),
    ('Metadata/Monsters/LeagueUltimatum/TrialMaster/TrialMasterBoss', 'guaranteed_unique', 'Yaomac''s Accord', 'unique', 9.5, 1, 1, 0, 1, 'estimated', 'poewiki The Trialmaster', 'Trialmaster'),
    ('Metadata/Monsters/LeagueUltimatum/TrialMaster/TrialMasterBoss', 'guaranteed_unique', 'Mahuxotl''s Machination', 'unique', 9.5, 1, 1, 0, 1, 'estimated', 'poewiki The Trialmaster', 'Trialmaster'),
    ('Metadata/Monsters/LeagueUltimatum/TrialMaster/TrialMasterBoss', 'guaranteed_unique', 'Hateforge', 'unique', 1.0, 1, 1, 0, 1, 'estimated', 'poewiki The Trialmaster: below 1%', 'Trialmaster');
