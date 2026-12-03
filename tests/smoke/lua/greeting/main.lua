-- Sample server module: greets each player entering the arena and counts visitors
-- in its saved data.
on('player.enter', function(p)
  local n = tonumber(store.get('visitors') or '0') + 1
  store.set('visitors', tostring(n))
  server.message(p.pid, 'Welcome to the Lua arena, ' .. p.name .. ' (visitor #' .. n .. ')')
end)
