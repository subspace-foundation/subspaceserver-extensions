-- A broken module: its enter handler never returns. The instruction budget stops it
-- and the zone keeps running; after repeated overruns it is disabled.
on('player.enter', function(p)
  while true do end
end)
