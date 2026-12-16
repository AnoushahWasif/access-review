-- A TOTP reset link (#184) is an invitation for an account that already exists: accepting it
-- enrols a new authenticator for that user instead of creating one.
ALTER TABLE invitations ADD COLUMN user_id uuid REFERENCES users (id);
