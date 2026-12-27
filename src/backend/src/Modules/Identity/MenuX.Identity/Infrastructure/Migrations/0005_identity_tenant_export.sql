-- Slice 8c (D8-3): permission tenant.export for the Owner only, because the export holds the names and email addresses
-- of the staff. Forced RLS also applies to the owner role, so FORCE is lifted for this seed only (as in 0002).
ALTER TABLE identity.role_permissions NO FORCE ROW LEVEL SECURITY;
INSERT INTO identity.role_permissions (role_id, permission_key) VALUES
    ('0193a000-0000-7000-8000-000000000001', 'tenant.export');
ALTER TABLE identity.role_permissions FORCE ROW LEVEL SECURITY;
