-- Supports bounded purging of expired sessions.
CREATE INDEX IF NOT EXISTS sessions_expiry ON sessions(expires_at);
