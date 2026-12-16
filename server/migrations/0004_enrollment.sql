-- Bind a registration challenge to the complete signed genesis and mailbox capability.
ALTER TABLE challenges ADD COLUMN registration_binding BLOB;
