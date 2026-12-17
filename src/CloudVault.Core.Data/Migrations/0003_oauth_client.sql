-- Which Google sign-in identity issued an account's refresh token: 'own' (the client the user imported) or 'builtin' (shipped with CloudVault).
-- A refresh token only works with the client that issued it. Accounts that already exist were all added with an imported client.
ALTER TABLE accounts ADD COLUMN oauth_client TEXT NOT NULL DEFAULT 'own';
