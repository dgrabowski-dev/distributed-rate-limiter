-- Generic cell rate algorithm (GCRA), atomically, in one round trip.
--
-- The key holds one number: the "theoretical arrival time" (TAT), the moment at which the bucket will be empty
-- again if no more requests arrive. A request is allowed when, after adding its cost, the TAT is no further ahead
-- of now than the burst allows. Constant memory per key, no background refill, and no boundary effects like a
-- fixed window's.
--
-- KEYS[1]  the partition key
-- ARGV[1]  emission interval in microseconds: period / limit, the time one request "costs"
-- ARGV[2]  burst: how many requests may arrive at once
-- ARGV[3]  cost of this request (permits)
--
-- Returns { allowed (0/1), remaining, retry_after_us, reset_after_us }

local emission = tonumber(ARGV[1])
local burst = tonumber(ARGV[2])
local cost = tonumber(ARGV[3])

-- The server's clock, so every app instance agrees on "now" whatever their own clocks say.
local time = redis.call('TIME')
local now = tonumber(time[1]) * 1000000 + tonumber(time[2])

local tolerance = emission * burst
local tat = tonumber(redis.call('GET', KEYS[1]))
if tat == nil or tat < now then
  tat = now
end

local new_tat = tat + emission * cost
local allow_at = new_tat - tolerance

if now < allow_at then
  -- Rejected: nothing is stored, so a rejected request does not use up capacity.
  local remaining = math.floor((tolerance - (tat - now)) / emission)
  if remaining < 0 then remaining = 0 end
  return { 0, remaining, allow_at - now, tat - now }
end

-- Allowed: store the new TAT for exactly as long as it matters.
local ttl_ms = math.ceil((new_tat - now) / 1000)
redis.call('SET', KEYS[1], string.format('%.0f', new_tat), 'PX', ttl_ms)
local remaining = math.floor((tolerance - (new_tat - now)) / emission)
return { 1, remaining, 0, new_tat - now }
