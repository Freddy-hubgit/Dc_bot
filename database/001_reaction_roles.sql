-- Apply to the desired Neon branch with a direct connection before running the bot.
CREATE TABLE IF NOT EXISTS public.reaction_roles (
    guild_id text NOT NULL CHECK (guild_id ~ '^[1-9][0-9]{0,19}$' AND guild_id::numeric <= 18446744073709551615),
    channel_id text NOT NULL CHECK (channel_id ~ '^[1-9][0-9]{0,19}$' AND channel_id::numeric <= 18446744073709551615),
    message_id text NOT NULL CHECK (message_id ~ '^[1-9][0-9]{0,19}$' AND message_id::numeric <= 18446744073709551615),
    emoji_key text NOT NULL CHECK (length(emoji_key) BETWEEN 1 AND 120),
    emoji_display text NOT NULL CHECK (length(emoji_display) BETWEEN 1 AND 160),
    role_id text NOT NULL CHECK (role_id ~ '^[1-9][0-9]{0,19}$' AND role_id::numeric <= 18446744073709551615),
    created_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT reaction_roles_pkey PRIMARY KEY (channel_id, message_id, emoji_key),
    CONSTRAINT reaction_roles_guild_role_unique UNIQUE (guild_id, role_id)
);
