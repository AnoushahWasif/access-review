-- An Admin has said this login belongs to nobody in the HR data, such as an outside consultant (#91).
-- Without it, unlinking a wrong match would last only until the next snapshot matched the email again.
ALTER TABLE users ADD COLUMN no_person boolean NOT NULL DEFAULT false;
