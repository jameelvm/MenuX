-- Week 8, navigation and roles: waiting invitations shown after sign-in. Runs as menux_owner.

-- The signed-in person isn't a member of the inviting business yet, so row-level security hides the invitation. This
-- function takes no argument: it only ever answers for the user of the session, with a verified email, and returns only
-- IDs. lower(): the citext operators aren't on the pinned search_path. Newest 20, so nobody can flood the page.
CREATE FUNCTION identity.my_invitations()
    RETURNS TABLE (tenant_id uuid, invitation_id uuid)
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path = pg_catalog, identity
AS $$
    SELECT i.tenant_id, i.id
    FROM identity.users u
    JOIN identity.invitations i ON lower(i.email::text) = lower(u.email::text)
    WHERE u.id = nullif(current_setting('app.user_id', true), '')::uuid
      AND u.status = 'active' AND u.email_verified_at IS NOT NULL
      AND i.status = 'pending' AND i.expires_at > now()
    ORDER BY i.created_at DESC, i.id
    LIMIT 20;
$$;
GRANT SELECT (email, status, expires_at, created_at) ON identity.invitations TO menux_rls_definer;
GRANT CREATE ON SCHEMA identity TO menux_rls_definer;
ALTER FUNCTION identity.my_invitations() OWNER TO menux_rls_definer;
REVOKE CREATE ON SCHEMA identity FROM menux_rls_definer;
REVOKE ALL ON FUNCTION identity.my_invitations() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION identity.my_invitations() TO menux_app;

CREATE INDEX invitations_waiting_person ON identity.invitations (lower(email::text)) WHERE status = 'pending';
