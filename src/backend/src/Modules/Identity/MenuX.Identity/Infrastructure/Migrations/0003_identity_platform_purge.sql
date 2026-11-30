-- Identity: platform access for the tenant purge (doc 07 §7.3 step 4.5, TI-12; week-2 deletion skeleton).
-- The purge worker (menux_platform, BYPASSRLS) removes the tenant's memberships, membership roles and
-- locations, and its custom roles; it deletes a user row only when the user has no other memberships.
-- Deleting the identity-provider account (Keycloak/Cognito) is added with identity handling in week 8.

GRANT USAGE ON SCHEMA identity TO menux_platform;
GRANT SELECT, DELETE ON identity.users, identity.memberships, identity.membership_roles,
    identity.membership_locations, identity.roles, identity.role_permissions TO menux_platform;
