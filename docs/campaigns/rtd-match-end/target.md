# Campaign rtd-match-end: every arena match ends

## Why

Operator playtest of v0.7.3 (2026-12-11): a solo Sion match never ended. She sat
alone in the final ring with 8 contenders alive elsewhere and hunted them down by
following camera drones.

The bench had the evidence and nobody read it. Of 6,472 Sion ArenaBench matches on
Yggdrasil, all 6,472 timed out at the 320 s bench cap, with a median of 9 of 12
alive and 1.43 kills per match. Desert completed 99%. The record carries
`timedOut`, but no aggregator, promotion gate or evolution scar reads it. The
bench cap (320 s) sits before the final ring (405 s), so the bench cannot observe
the live failure. Live play has no time cap at all.

Root causes (Eyes, 2026-12-11):

- Bots have no pathfinding. Each brain steers at the safe-ring centre with local
  probes, blind to rail cuttings, rivers and rubble, and stuck recovery loops
  forever.
- Outside-ring enforcement is spectator ClearanceAggro (operator ruling: the same
  meter camera swatting fills, not ring damage). Spectators need live line of
  sight or a prior sighting, so an occluded or stranded contender survives
  forever. Camera drones see them; spectators never learn what drones see.

## Design truths this campaign produces

- **match-ends**: every Sion and Desert match reaches `Completed` in live play
  and in the bench, with and without orbital drops.
- **bench-sees-live**: the bench runs the live match rules past the final ring,
  so it cannot structurally hide a match that would not end.
- **completion-is-gated**: completion rate, end reason and alive-at-end are
  recorded and a regression fails promotion and appears in the balance report.
- **one-ring-goal-owner**: one owner computes how a contender gets to the safe
  ring over the real traversable world; brains consume it, none duplicate it.
- **stuck-makes-progress**: stuck recovery makes progress along that route
  instead of looping in place.
- **broadcast-sees-what-drones-see**: what the camera-drone swarm observes is
  target knowledge for ring clearance, so an out-of-ring contender is found.
- **ring-is-lethal**: outside-ring spectator pressure rises monotonically while
  a contender stays out, through reinforcement rate, hunter count and gear tier
  only (operator: no stat multipliers), to a ceiling of top gear at the shortest
  reinforcement interval across the spectator body budget. It is tuned so the
  strongest single squad (4 contenders, top gear) held outside the final ring is
  eliminated within T seconds (target 90 s). The escalation is one tunable
  curve, because a later hidden endgame (holding a secret stronghold after the
  ring passes it, survivable only when contenders band together and sacrifice to
  buy time for a puzzle) depends on the ring being deadly and on that curve being
  tunable past any one squad. The stronghold itself is not built here.
- **nav-serves-every-goal**: the route owner serves every destination a brain
  chases (ring, loot, chassis pods, targets), not only the ring centre. In the
  v0.7.3 playtest most surviving Sion contenders were still in their starting
  dune buggies.
- **arena-is-drivable**: at least 95% of each map's open ground lies in the giant
  connected component for every chassis class, every sealed pocket of 12 or more
  cells has designed crossings, and open ground holds no one-way traps (a drop a
  rig cannot climb back out of). Traversability derives from the real collision
  geometry, through one predicate calibrated against physics.
- **tick-budget**: Sion server tick and bench throughput stay within budget.
- **ring-centre-seeded**: the final ring centre is randomized per match from the
  match seed, on traversable ground; every intermediate ring contains the final
  ring; clients read the server's centre, never re-derive it.

## Not in scope

Ring damage as a mechanic (the ring kills through spectator escalation, not a
DPS field, unless a backstop question says otherwise), the hidden stronghold
endgame, balance retuning of chassis and weapons, spectator tactical placement
(queued separately), visual work.
