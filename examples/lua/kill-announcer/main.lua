-- Kill announcer: a sample Lua server module (lua-server-api 0.2.0).
-- Announces kills to the arena, calls out streaks, and answers "!kills" in
-- public or team chat with the sender's count for this session.

local kills = {}   -- pid -> kills this session
local streak = {}  -- pid -> kills since the player's last death

on('player.kill', function(killer, killed, bounty, flags)
  streak[killed.pid] = nil
  if killer.pid == killed.pid then
    server.arena_message(killed.name .. ' self-destructed')
    return
  end
  kills[killer.pid] = (kills[killer.pid] or 0) + 1
  streak[killer.pid] = (streak[killer.pid] or 0) + 1

  local line = killer.name .. ' killed ' .. killed.name .. ' (' .. bounty .. ')'
  if flags > 0 then
    line = line .. ' and took ' .. flags .. ' flag' .. (flags == 1 and '' or 's')
  end
  server.arena_message(line)

  local s = streak[killer.pid]
  if s >= 3 then
    server.arena_message(killer.name .. ' is on a ' .. s .. '-kill streak!')
  end
end)

on('chat.message', function(p, kind, text)
  if text == '!kills' and (kind == 'public' or kind == 'team') then
    server.message(p.pid, 'Kills this session: ' .. (kills[p.pid] or 0))
  end
end)

on('player.leave', function(p)
  kills[p.pid] = nil
  streak[p.pid] = nil
end)
