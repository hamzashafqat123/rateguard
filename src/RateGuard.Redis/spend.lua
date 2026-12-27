-- Refill one bucket and try to spend from it. Redis runs the whole script as a single step.
--
-- KEYS[1]  hash with two fields: level (units) and at (server clock, microseconds)
-- ARGV     1: level of a full bucket   2: units refilled per microsecond   3: price in units
-- Returns  { allowed, level, at, now }
--
-- Every value is an integer below 2^53, so Lua's doubles hold it exactly.
local full = tonumber(ARGV[1])
local refill = tonumber(ARGV[2])
local price = tonumber(ARGV[3])

local clock = redis.call('TIME')
local now = tonumber(clock[1]) * 1000000 + tonumber(clock[2])

-- Rounds up without trusting floating-point division for the last digit.
local function micros_to_gain(units)
  local micros = math.floor(units / refill)
  if micros * refill < units then micros = micros + 1 end
  return micros
end

local saved = redis.call('HMGET', KEYS[1], 'level', 'at')
local level = tonumber(saved[1] or '')
local at = tonumber(saved[2] or '')

if not level or not at then
  level, at = full, now
else
  if level > full then level = full end
  if now > at then
    local elapsed = now - at
    if elapsed >= micros_to_gain(full - level) then
      level = full
    else
      level = level + elapsed * refill
    end
    at = now
  end
end

if level < price then
  -- Nothing to save: the stored level and time still describe this bucket.
  return { 0, level, at, now }
end

level = level - price
-- A missing key means "full", so the key may only expire once the bucket has refilled. One second of margin.
local ttl = math.ceil((at - now + micros_to_gain(full - level)) / 1000) + 1000
-- %.0f because Lua 5.1 prints large numbers in a shortened form and would lose digits.
redis.call('HSET', KEYS[1], 'level', string.format('%.0f', level), 'at', string.format('%.0f', at))
redis.call('PEXPIRE', KEYS[1], string.format('%.0f', ttl))

return { 1, level, at, now }
