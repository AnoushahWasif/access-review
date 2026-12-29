-- Sign-in through the company's identity provider (#5). A login is linked to one company account at most, and
-- an Admin can take the link away again, which is what the DELETE is for.
DROP INDEX user_logins_user;
CREATE UNIQUE INDEX user_logins_one_per_user ON user_logins (user_id);

GRANT DELETE ON user_logins TO access_review_app;
