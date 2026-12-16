using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Mls;

public sealed partial class MlsGroupSession
{
    public MlsCommitResult CreateCommit(
        IReadOnlyList<Proposal>? inlineProposals = null,
        bool forcePath = false,
        IReadOnlyDictionary<string, byte[]>? externalPsks = null,
        ulong? nowUnixSeconds = null,
        Func<MlsLeafNode, uint, bool>? rosterValidator = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        var proposalList = new List<(uint SenderLeaf, Proposal Proposal)>();
        var commitRefs = new List<ProposalOrRef>();

        foreach (var (refHex, (senderLeaf, prop)) in pendingProposals)
        {
            proposalList.Add((senderLeaf, prop));
            commitRefs.Add(new ProposalOrRef(true, null, Convert.FromHexString(refHex)));
        }
        if (inlineProposals is not null)
        {
            foreach (var p in inlineProposals)
            {
                proposalList.Add((OwnLeafIndex, p));
                commitRefs.Add(new ProposalOrRef(false, p, null));
            }
        }

        var nextTree = Tree.Clone();
        var nextExtensions = GroupContext.Extensions;
        var nextNodeKeys = CloneNodeKeys();
        var addedLeaves = new List<(int LeafIndex, MlsKeyPackage KeyPackage)>();
        var pskIds = new List<PskId>();
        bool pathRequired = forcePath || proposalList.Count == 0;

        ApplyProposalsToTree(
            proposalList, nextTree, ref nextExtensions, addedLeaves, pskIds, ref pathRequired, nowUnixSeconds, rosterValidator);
        PruneStaleNodeKeys(nextTree, nextNodeKeys, OwnLeafIndex);

        if (nextTree.GetLeaf(checked((int)OwnLeafIndex)) is null)
            throw new InvalidOperationException("Committer cannot remove own leaf.");

        var addedLeafSet = new HashSet<uint>(addedLeaves.Select(a => (uint)a.LeafIndex));
        UpdatePath? updatePath = null;
        byte[] commitSecret = new byte[suite.HashSize];
        var pathSecretsByNode = new Dictionary<int, byte[]>();
        byte[] nextLeafSigPriv = leafSignaturePrivateKey.ToArray();

        if (pathRequired)
        {
            var filtered = nextTree.FilteredDirectPath(checked((int)OwnLeafIndex));
            byte[] currentPathSecret = RandomNumberGenerator.GetBytes(suite.HashSize);
            var provisionalNodes = new (int NodeIndex, int SiblingIndex, byte[] PathSecret, byte[] PrivKey, byte[] PubKey)[filtered.Length];

            try
            {
                for (int i = 0; i < filtered.Length; i++)
                {
                    byte[] nodeSecret = suite.ExpandWithLabel(currentPathSecret, "node", [], suite.HashSize);
                    var (nPriv, nPub) = suite.Hpke.DeriveKeyPair(nodeSecret);
                    CryptographicOperations.ZeroMemory(nodeSecret);

                    provisionalNodes[i] = (filtered[i].NodeIndex, filtered[i].SiblingIndex, currentPathSecret.ToArray(), nPriv, nPub);
                    pathSecretsByNode[filtered[i].NodeIndex] = currentPathSecret.ToArray();

                    byte[] nextPs = suite.ExpandWithLabel(currentPathSecret, "path", [], suite.HashSize);
                    CryptographicOperations.ZeroMemory(currentPathSecret);
                    currentPathSecret = nextPs;
                }

                commitSecret = currentPathSecret;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(currentPathSecret);
                throw;
            }

            byte[] currentParentHash = [];
            for (int i = filtered.Length - 1; i >= 0; i--)
            {
                var pNode = provisionalNodes[i];
                nextTree.SetParent(pNode.NodeIndex, new MlsParentNode(pNode.PubKey, currentParentHash, []));
                nextNodeKeys[pNode.NodeIndex] = pNode.PrivKey;
                currentParentHash = nextTree.ComputeParentHash(suite, pNode.PubKey, currentParentHash, pNode.SiblingIndex, []);
            }

            var (newLeafEncPriv, newLeafEncPub) = suite.Hpke.GenerateKeyPair();
            var existingOwnLeaf = nextTree.GetLeaf(checked((int)OwnLeafIndex))!;
            var newOwnLeaf = MlsLeafNode.CreateSigned(
                suite,
                newLeafEncPub,
                existingOwnLeaf.SignatureKey,
                nextLeafSigPriv,
                existingOwnLeaf.Credential,
                existingOwnLeaf.Capabilities,
                LeafNodeSource.Commit,
                lifetime: null,
                parentHash: currentParentHash,
                existingOwnLeaf.Extensions,
                GroupContext.GroupId,
                OwnLeafIndex);
            nextTree.SetLeaf(checked((int)OwnLeafIndex), newOwnLeaf);
            nextNodeKeys[TreeMath.LeafToNode(checked((int)OwnLeafIndex))] = newLeafEncPriv;

            var provisionalContext = new MlsGroupContext(
                ProtocolVersion.Mls10,
                suite.Id,
                GroupContext.GroupId,
                GroupContext.Epoch + 1,
                nextTree.ComputeTreeHash(suite),
                GroupContext.ConfirmedTranscriptHash,
                nextExtensions);
            byte[] provisionalCtxBytes = provisionalContext.Encode();

            var pathNodes = new UpdatePathNode[filtered.Length];
            for (int i = 0; i < filtered.Length; i++)
            {
                var pNode = provisionalNodes[i];
                int[] resolution = nextTree.Resolve(pNode.SiblingIndex, addedLeafSet);
                var cts = new HpkeCiphertext[resolution.Length];
                for (int r = 0; r < resolution.Length; r++)
                {
                    byte[] targetPub = nextTree[resolution[r]]!.EncryptionKey;
                    var (kemOut, ct) = suite.EncryptWithLabel(targetPub, "UpdatePathNode", provisionalCtxBytes, pNode.PathSecret);
                    cts[r] = new HpkeCiphertext(kemOut, ct);
                }
                CryptographicOperations.ZeroMemory(pNode.PathSecret);
                pathNodes[i] = new UpdatePathNode(pNode.PubKey, cts);
            }

            updatePath = new UpdatePath(newOwnLeaf, pathNodes);
        }

        var commit = new MlsCommit(commitRefs.ToArray(), updatePath);
        var commitFramed = new FramedContent(
            GroupContext.GroupId,
            GroupContext.Epoch,
            MlsSender.Member(OwnLeafIndex),
            [],
            ContentType.Commit,
            null,
            null,
            commit);

        byte[] tbsPriv = commitFramed.EncodeTbs(WireFormat.PrivateMessage, GroupContext);
        byte[] sigPriv = suite.SignWithLabel(nextLeafSigPriv, "FramedContentTBS", tbsPriv);
        CryptographicOperations.ZeroMemory(tbsPriv);

        var acForTranscript = new AuthenticatedContent(
            WireFormat.PrivateMessage, commitFramed, new FramedContentAuthData(sigPriv, []));
        byte[] interimInput = acForTranscript.EncodeConfirmedTranscriptInput();
        byte[] confirmedBuf = new byte[interimTranscriptHash.Length + interimInput.Length];
        interimTranscriptHash.CopyTo(confirmedBuf);
        interimInput.CopyTo(confirmedBuf.AsSpan(interimTranscriptHash.Length));
        byte[] newConfirmedHash = suite.Hash(confirmedBuf);

        byte[] newTreeHash = nextTree.ComputeTreeHash(suite);
        var nextGroupContext = new MlsGroupContext(
            ProtocolVersion.Mls10,
            suite.Id,
            GroupContext.GroupId,
            GroupContext.Epoch + 1,
            newTreeHash,
            newConfirmedHash,
            nextExtensions);

        var resolvedPsks = ResolvePsks(pskIds.ToArray(), externalPsks, GroupContext.GroupId, resumptionPsks);
        byte[] pskSecret = PskDerivation.ComputePskSecret(suite, resolvedPsks);
        using var nextSecrets = MlsEpochSecrets.DeriveFromCommit(
            suite, initSecret, commitSecret, pskSecret, nextGroupContext.Encode());
        CryptographicOperations.ZeroMemory(commitSecret);
        CryptographicOperations.ZeroMemory(pskSecret);

        byte[] confirmationTag = nextSecrets.ComputeConfirmationTag(newConfirmedHash);
        byte[] newInterimHash = TranscriptHashes.ComputeInterim(suite, newConfirmedHash, confirmationTag);

        byte[] privateCommitBytes = SealPrivateContent(commitFramed, sigPriv, confirmationTag, paddingLength: 0);

        byte[] tbsPub = commitFramed.EncodeTbs(WireFormat.PublicMessage, GroupContext);
        byte[] sigPub = suite.SignWithLabel(nextLeafSigPriv, "FramedContentTBS", tbsPub);
        CryptographicOperations.ZeroMemory(tbsPub);
        var pubAuth = new FramedContentAuthData(sigPub, confirmationTag);
        var pubMsgUnsigned = new PublicMessage(commitFramed, pubAuth, null);
        byte[] membershipTag = suite.Hmac(membershipKey, pubMsgUnsigned.EncodeTbm(GroupContext));
        byte[] publicCommitBytes = (pubMsgUnsigned with { MembershipTag = membershipTag }).EncodeMlsMessage();

        byte[]? welcomeBytes = null;
        if (addedLeaves.Count > 0)
        {
            var ratchetExt = new MlsExtension(0x0002, nextTree.EncodeRatchetTree());
            var groupInfo = GroupInfo.CreateSigned(
                suite,
                nextGroupContext,
                [ratchetExt],
                confirmationTag,
                OwnLeafIndex,
                nextLeafSigPriv);
            byte[] giBytes = groupInfo.Encode();

            var (wKey, wNonce) = MlsEpochSecrets.WelcomeKeyAndNonce(suite, nextSecrets.WelcomeSecret);
            byte[] encryptedGi = suite.Hpke.AeadSeal(wKey, wNonce, [], giBytes);
            CryptographicOperations.ZeroMemory(wKey);
            CryptographicOperations.ZeroMemory(wNonce);

            var encryptedSecrets = new EncryptedGroupSecrets[addedLeaves.Count];
            byte[] joinerSecret = nextSecrets.CloneJoinerSecret();
            try
            {
                for (int i = 0; i < addedLeaves.Count; i++)
                {
                    var (newLeafIdx, kp) = addedLeaves[i];
                    byte[]? psForJoiner = null;
                    if (updatePath is not null)
                    {
                        int lca = TreeMath.CommonAncestor(
                            TreeMath.LeafToNode(checked((int)OwnLeafIndex)),
                            TreeMath.LeafToNode(newLeafIdx));
                        pathSecretsByNode.TryGetValue(lca, out psForJoiner);
                    }
                    var gs = new GroupSecrets(joinerSecret, psForJoiner, pskIds.ToArray());
                    byte[] gsBytes = gs.Encode();
                    var (kemOut, ct) = suite.EncryptWithLabel(kp.InitKey, "Welcome", encryptedGi, gsBytes);
                    CryptographicOperations.ZeroMemory(gsBytes);
                    encryptedSecrets[i] = new EncryptedGroupSecrets(kp.Reference(suite), new HpkeCiphertext(kemOut, ct));
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(joinerSecret);
            }

            welcomeBytes = new Welcome(suite.Id, encryptedSecrets, encryptedGi).EncodeMlsMessage();
        }

        foreach (byte[] ps in pathSecretsByNode.Values)
            CryptographicOperations.ZeroMemory(ps);

        var nextSecretTree = new SecretTree(suite, nextTree.LeafCount, nextSecrets.EncryptionSecret);
        var nextSession = new MlsGroupSession(
            suite,
            policy,
            nextGroupContext,
            nextTree,
            OwnLeafIndex,
            nextLeafSigPriv,
            nextNodeKeys,
            nextSecrets.InitSecret.ToArray(),
            newInterimHash,
            nextSecretTree,
            nextSecrets.SenderDataSecret.ToArray(),
            nextSecrets.ConfirmationKey.ToArray(),
            nextSecrets.MembershipKey.ToArray(),
            nextSecrets.ExporterSecret.ToArray(),
            nextSecrets.ResumptionPsk.ToArray(),
            nextSecrets.EpochAuthenticator.ToArray(),
            null,
            CloneResumptionPsks());

        return new MlsCommitResult(privateCommitBytes, publicCommitBytes, welcomeBytes, nextSession);
    }

    public MlsGroupSession ProcessCommit(
        AuthenticatedContent commitContent,
        IReadOnlyDictionary<string, byte[]>? externalPsks = null,
        ulong? nowUnixSeconds = null,
        Func<MlsLeafNode, uint, bool>? rosterValidator = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        if (commitContent.Content.ContentType != ContentType.Commit || commitContent.Content.Commit is null)
            throw new InvalidDataException("Expected Commit content.");

        if (!commitContent.Content.GroupId.AsSpan().SequenceEqual(GroupContext.GroupId) ||
            commitContent.Content.Epoch != GroupContext.Epoch)
            throw new InvalidDataException("Commit group_id or epoch mismatch.");

        if (commitContent.Content.Sender.Type != SenderType.Member)
            throw new InvalidDataException("External commits are disallowed.");

        uint senderLeaf = commitContent.Content.Sender.LeafIndex!.Value;
        var senderNode = Tree.GetLeaf(checked((int)senderLeaf))
            ?? throw new InvalidDataException("Commit sender leaf is blank.");

        if (!commitContent.VerifySignature(suite, senderNode.SignatureKey, GroupContext))
            throw new InvalidDataException("Commit signature invalid.");

        var commit = commitContent.Content.Commit;
        var proposalList = new List<(uint SenderLeaf, Proposal Proposal)>();
        foreach (var pr in commit.Proposals)
        {
            if (pr.IsReference)
            {
                string key = Convert.ToHexString(pr.Reference!);
                if (!pendingProposals.TryGetValue(key, out var found))
                    throw new InvalidDataException($"Unknown ProposalRef {key} in Commit.");
                proposalList.Add(found);
            }
            else
            {
                proposalList.Add((senderLeaf, pr.Proposal!));
            }
        }

        var nextTree = Tree.Clone();
        var nextExtensions = GroupContext.Extensions;
        var nextNodeKeys = CloneNodeKeys();
        var addedLeaves = new List<(int LeafIndex, MlsKeyPackage KeyPackage)>();
        var pskIds = new List<PskId>();
        bool pathRequired = false;

        ApplyProposalsToTree(
            proposalList, nextTree, ref nextExtensions, addedLeaves, pskIds, ref pathRequired, nowUnixSeconds, rosterValidator);
        PruneStaleNodeKeys(nextTree, nextNodeKeys, OwnLeafIndex);

        if (nextTree.GetLeaf(checked((int)OwnLeafIndex)) is null)
            throw new InvalidOperationException("Local device was removed in this Commit.");

        if (pathRequired && commit.Path is null)
            throw new InvalidDataException("Commit requires UpdatePath.");

        var addedLeafSet = new HashSet<uint>(addedLeaves.Select(a => (uint)a.LeafIndex));
        byte[] commitSecret = new byte[suite.HashSize];

        if (commit.Path is not null)
        {
            var filtered = nextTree.FilteredDirectPath(checked((int)senderLeaf));
            if (commit.Path.Nodes.Length != filtered.Length)
                throw new InvalidDataException("UpdatePath node count mismatch.");

            byte[] runningParentHash = [];
            for (int i = filtered.Length - 1; i >= 0; i--)
            {
                int nodeIdx = filtered[i].NodeIndex;
                byte[] encKey = commit.Path.Nodes[i].EncryptionKey;
                nextTree.SetParent(nodeIdx, new MlsParentNode(encKey, runningParentHash, []));
                runningParentHash = nextTree.ComputeParentHash(suite, encKey, runningParentHash, filtered[i].SiblingIndex, []);
            }

            if (commit.Path.LeafNode.Source != LeafNodeSource.Commit)
                throw new InvalidDataException("UpdatePath leaf must have source=commit.");
            if (commit.Path.LeafNode.ParentHash is null ||
                !CryptographicOperations.FixedTimeEquals(commit.Path.LeafNode.ParentHash, runningParentHash))
                throw new InvalidDataException("UpdatePath leaf parent_hash mismatch.");
            if (!commit.Path.LeafNode.VerifySignature(suite, GroupContext.GroupId, senderLeaf))
                throw new InvalidDataException("UpdatePath leaf signature invalid.");

            nextTree.SetLeaf(checked((int)senderLeaf), commit.Path.LeafNode);

            var provisionalContext = new MlsGroupContext(
                ProtocolVersion.Mls10,
                suite.Id,
                GroupContext.GroupId,
                GroupContext.Epoch + 1,
                nextTree.ComputeTreeHash(suite),
                GroupContext.ConfirmedTranscriptHash,
                nextExtensions);
            byte[] provisionalCtxBytes = provisionalContext.Encode();

            int lca = TreeMath.CommonAncestor(
                TreeMath.LeafToNode(checked((int)senderLeaf)),
                TreeMath.LeafToNode(checked((int)OwnLeafIndex)));
            int lcaPos = Array.FindIndex(filtered, f => f.NodeIndex == lca);
            if (lcaPos < 0)
                throw new InvalidDataException("Cannot locate common ancestor in filtered direct path.");

            int[] resolution = nextTree.Resolve(filtered[lcaPos].SiblingIndex, addedLeafSet);
            if (resolution.Length != commit.Path.Nodes[lcaPos].EncryptedPathSecret.Length)
                throw new InvalidDataException("UpdatePath ciphertext count mismatch.");

            byte[]? currentPathSecret = null;
            for (int r = 0; r < resolution.Length; r++)
            {
                if (nextNodeKeys.TryGetValue(resolution[r], out byte[]? myNodePriv))
                {
                    var ct = commit.Path.Nodes[lcaPos].EncryptedPathSecret[r];
                    currentPathSecret = suite.DecryptWithLabel(myNodePriv, ct.KemOutput, "UpdatePathNode", provisionalCtxBytes, ct.Ciphertext);
                    break;
                }
            }

            if (currentPathSecret is null)
                throw new InvalidDataException("No decryptable UpdatePathNode key for local leaf.");

            for (int i = lcaPos; i < filtered.Length; i++)
            {
                byte[] nodeSecret = suite.ExpandWithLabel(currentPathSecret, "node", [], suite.HashSize);
                var (nPriv, nPub) = suite.Hpke.DeriveKeyPair(nodeSecret);
                CryptographicOperations.ZeroMemory(nodeSecret);

                if (!nPub.AsSpan().SequenceEqual(commit.Path.Nodes[i].EncryptionKey))
                {
                    CryptographicOperations.ZeroMemory(nPriv);
                    CryptographicOperations.ZeroMemory(currentPathSecret);
                    throw new InvalidDataException("Derived UpdatePath node public key mismatch.");
                }

                nextNodeKeys[filtered[i].NodeIndex] = nPriv;
                byte[] nextPs = suite.ExpandWithLabel(currentPathSecret, "path", [], suite.HashSize);
                CryptographicOperations.ZeroMemory(currentPathSecret);
                currentPathSecret = nextPs;
            }
            commitSecret = currentPathSecret;
        }

        if (!nextTree.ValidateTree(suite, GroupContext.GroupId, nowUnixSeconds))
            throw new InvalidDataException("Post-commit ratchet tree validation failed.");

        var (newConfirmedHash, newInterimHash) = TranscriptHashes.Advance(suite, interimTranscriptHash, commitContent);
        var nextGroupContext = new MlsGroupContext(
            ProtocolVersion.Mls10,
            suite.Id,
            GroupContext.GroupId,
            GroupContext.Epoch + 1,
            nextTree.ComputeTreeHash(suite),
            newConfirmedHash,
            nextExtensions);

        var resolvedPsks = ResolvePsks(pskIds.ToArray(), externalPsks, GroupContext.GroupId, resumptionPsks);
        byte[] pskSecret = PskDerivation.ComputePskSecret(suite, resolvedPsks);
        using var nextSecrets = MlsEpochSecrets.DeriveFromCommit(
            suite, initSecret, commitSecret, pskSecret, nextGroupContext.Encode());
        CryptographicOperations.ZeroMemory(commitSecret);
        CryptographicOperations.ZeroMemory(pskSecret);

        if (commitContent.Auth.ConfirmationTag is null ||
            !nextSecrets.VerifyConfirmationTag(newConfirmedHash, commitContent.Auth.ConfirmationTag))
            throw new InvalidDataException("Commit confirmation_tag verification failed.");

        var nextSecretTree = new SecretTree(suite, nextTree.LeafCount, nextSecrets.EncryptionSecret);
        return new MlsGroupSession(
            suite,
            policy,
            nextGroupContext,
            nextTree,
            OwnLeafIndex,
            leafSignaturePrivateKey.ToArray(),
            nextNodeKeys,
            nextSecrets.InitSecret.ToArray(),
            newInterimHash,
            nextSecretTree,
            nextSecrets.SenderDataSecret.ToArray(),
            nextSecrets.ConfirmationKey.ToArray(),
            nextSecrets.MembershipKey.ToArray(),
            nextSecrets.ExporterSecret.ToArray(),
            nextSecrets.ResumptionPsk.ToArray(),
            nextSecrets.EpochAuthenticator.ToArray(),
            null,
            CloneResumptionPsks());
    }

    private void ApplyProposalsToTree(
        IReadOnlyList<(uint SenderLeaf, Proposal Proposal)> proposals,
        RatchetTree nextTree,
        ref MlsExtension[] nextExtensions,
        List<(int LeafIndex, MlsKeyPackage KeyPackage)> addedLeaves,
        List<PskId> pskIds,
        ref bool pathRequired,
        ulong? nowUnixSeconds,
        Func<MlsLeafNode, uint, bool>? rosterValidator)
    {
        var touchedLeaves = new HashSet<uint>();
        var updates = new List<(uint SenderLeaf, MlsLeafNode Leaf)>();
        var removes = new List<uint>();
        var adds = new List<MlsKeyPackage>();

        foreach (var (senderLeaf, prop) in proposals)
        {
            switch (prop.Type)
            {
                case ProposalType.Update:
                    if (!touchedLeaves.Add(senderLeaf))
                        throw new InvalidDataException("Multiple Update/Remove proposals for same leaf.");
                    updates.Add((senderLeaf, prop.UpdateLeafNode!));
                    pathRequired = true;
                    break;
                case ProposalType.Remove:
                    uint target = prop.RemoveLeaf!.Value;
                    if (!touchedLeaves.Add(target))
                        throw new InvalidDataException("Multiple Update/Remove proposals for same leaf.");
                    if (nextTree.GetLeaf(checked((int)target)) is null)
                        throw new InvalidDataException("Cannot remove blank leaf.");
                    removes.Add(target);
                    pathRequired = true;
                    break;
                case ProposalType.Add:
                    adds.Add(prop.AddKeyPackage!);
                    break;
                case ProposalType.Psk:
                    pskIds.Add(prop.Psk!);
                    break;
                case ProposalType.GroupContextExtensions:
                    if (policy == MlsSecurityPolicy.StrictProduction && prop.GroupContextExtensions!.Length > 0)
                        throw new InvalidDataException("Unapproved GroupContextExtensions disallowed.");
                    nextExtensions = prop.GroupContextExtensions!;
                    pathRequired = true;
                    break;
                default:
                    throw new InvalidDataException($"Proposal type {prop.Type} disallowed.");
            }
        }

        foreach (var (senderLeaf, leaf) in updates)
        {
            if (leaf.Source != LeafNodeSource.Update || !leaf.VerifySignature(suite, GroupContext.GroupId, senderLeaf))
                throw new InvalidDataException("Invalid Update leaf signature.");
            if (rosterValidator is not null && !rosterValidator(leaf, senderLeaf))
                throw new InvalidDataException("Update leaf rejected by roster policy.");
            nextTree.UpdateLeaf(checked((int)senderLeaf), leaf);
        }

        foreach (uint rem in removes)
            nextTree.RemoveLeaf(checked((int)rem));

        foreach (var kp in adds)
        {
            if (!kp.Verify(suite, nowUnixSeconds))
                throw new InvalidDataException("Invalid Add KeyPackage signature or lifetime.");
            int newIndex = nextTree.AddLeaf(kp.LeafNode);
            if (rosterValidator is not null && !rosterValidator(kp.LeafNode, (uint)newIndex))
                throw new InvalidDataException("Added KeyPackage rejected by roster policy.");
            addedLeaves.Add((newIndex, kp));
        }
    }

    private Dictionary<ulong, byte[]> CloneResumptionPsks()
    {
        // Carry forward only the immediately preceding epoch's PSK.
        // Older resumption secrets are not needed by the current client workflows.
        return new Dictionary<ulong, byte[]>(1)
        {
            [GroupContext.Epoch] = resumptionPsk.ToArray()
        };
    }

    private static (PskId Id, byte[] Psk)[] ResolvePsks(
        PskId[] ids,
        IReadOnlyDictionary<string, byte[]>? externalPsks,
        byte[]? groupId = null,
        IReadOnlyDictionary<ulong, byte[]>? resumptionPsks = null)
    {
        if (ids.Length == 0)
            return [];

        var result = new (PskId, byte[])[ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            var id = ids[i];
            if (id.PskType == 1 && id.Id is not null && externalPsks is not null &&
                externalPsks.TryGetValue(Convert.ToHexString(id.Id), out byte[]? extPsk))
            {
                result[i] = (id, extPsk);
            }
            else if (id.PskType == 2 && id.UsageEpoch.HasValue && id.UsageGroupId is not null &&
                     groupId is not null && id.UsageGroupId.AsSpan().SequenceEqual(groupId) &&
                     resumptionPsks is not null && resumptionPsks.TryGetValue(id.UsageEpoch.Value, out byte[]? resPsk))
            {
                result[i] = (id, resPsk);
            }
            else
            {
                throw new InvalidDataException("Missing required PSK.");
            }
        }
        return result;
    }

    private Dictionary<int, byte[]> CloneNodeKeys()
    {
        var copy = new Dictionary<int, byte[]>(nodePrivateKeys.Count);
        foreach (var (k, v) in nodePrivateKeys)
            copy[k] = v.ToArray();
        return copy;
    }

    private static void PruneStaleNodeKeys(RatchetTree tree, Dictionary<int, byte[]> nodeKeys, uint ownLeafIndex)
    {
        int maxNodes = TreeMath.NodeCount(TreeMath.PowerOfTwoLeaves(tree.LeafCount));
        int ownNode = TreeMath.LeafToNode(checked((int)ownLeafIndex));
        List<int>? stale = null;
        foreach (int node in nodeKeys.Keys)
        {
            bool invalid = node < 0 || node >= maxNodes ||
                (TreeMath.IsLeaf(node) ? node != ownNode : tree.GetParent(node) is null);
            if (invalid)
                (stale ??= []).Add(node);
        }
        if (stale is null) return;
        foreach (int node in stale)
        {
            if (nodeKeys.Remove(node, out byte[]? key))
                CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] EncodeLeaf(MlsLeafNode leaf)
    {
        using var w = new TlsWriter();
        leaf.WriteTo(w);
        return w.ToArray();
    }

    public byte[] ExportSnapshot()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var w = new TlsWriter(4096);
        w.WriteUint16((ushort)suite.Id);
        w.WriteUint8((byte)policy);
        w.WriteUint32(OwnLeafIndex);
        w.WriteVector(GroupContext.Encode());
        w.WriteVector(Tree.EncodeRatchetTree());
        w.WriteVector(leafSignaturePrivateKey);
        w.WriteVector(initSecret);
        w.WriteVector(interimTranscriptHash);
        w.WriteVector(senderDataSecret);
        w.WriteVector(confirmationKey);
        w.WriteVector(membershipKey);
        w.WriteVector(exporterSecret);
        w.WriteVector(resumptionPsk);
        w.WriteVector(epochAuthenticator);
        byte[] serializedTree = secretTree.SerializeState();
        try { w.WriteVector(serializedTree); }
        finally { CryptographicOperations.ZeroMemory(serializedTree); }
        w.WriteUint32((uint)nodePrivateKeys.Count);
        foreach (var (node, key) in nodePrivateKeys)
        {
            w.WriteUint32((uint)node);
            w.WriteVector(key);
        }
        w.WriteUint32((uint)pendingProposals.Count);
        foreach (var (propRef, (senderLeaf, prop)) in pendingProposals)
        {
            w.WriteVector(Convert.FromHexString(propRef));
            w.WriteUint32(senderLeaf);
            using var pw = new TlsWriter(512);
            prop.WriteTo(pw);
            w.WriteVector(pw.WrittenSpan);
        }
        return w.ToArray();
    }

    public static MlsGroupSession ImportSnapshot(ReadOnlySpan<byte> bytes) =>
        ImportSnapshot(bytes, out _);

    internal static MlsGroupSession ImportSnapshot(ReadOnlySpan<byte> bytes, out bool prunedNodeKeys)
    {
        prunedNodeKeys = false;
        var r = new TlsReader(bytes);
        ushort suiteId = r.ReadUint16();
        var policy = (MlsSecurityPolicy)r.ReadUint8();
        if (!Enum.IsDefined(policy))
            throw new InvalidDataException("Invalid persisted MLS security policy.");
        var suite = MlsCipherSuite.FromId(suiteId, allowControlSuites: policy == MlsSecurityPolicy.RfcVectorConformance);
        uint ownLeaf = r.ReadUint32();

        var ctxReader = new TlsReader(r.ReadVector(65_536));
        var ctx = MlsGroupContext.ReadFrom(ref ctxReader);
        ctxReader.EnsureConsumed();
        if (ctx.Version != ProtocolVersion.Mls10 || ctx.CipherSuite != suite.Id || ctx.GroupId.Length == 0)
            throw new InvalidDataException("Invalid persisted MLS group context.");

        var tree = RatchetTree.DecodeRatchetTree(r.ReadVector(4_194_304));
        if (ownLeaf >= tree.LeafCount || tree.GetLeaf((int)ownLeaf) is null)
            throw new InvalidDataException("Invalid persisted MLS local leaf.");

        byte[] sigPriv = [], initSec = [], interim = [], senderData = [], confKey = [];
        byte[] memKey = [], expSec = [], resPsk = [], auth = [];
        SecretTree? st = null;
        Dictionary<int, byte[]>? nodeKeys = null;
        bool succeeded = false;
        try
        {
            sigPriv = r.ReadVector(1024).ToArray();
            initSec = r.ReadVector(128).ToArray();
            interim = r.ReadVector(128).ToArray();
            senderData = r.ReadVector(128).ToArray();
            confKey = r.ReadVector(128).ToArray();
            memKey = r.ReadVector(128).ToArray();
            expSec = r.ReadVector(128).ToArray();
            resPsk = r.ReadVector(128).ToArray();
            auth = r.ReadVector(128).ToArray();
            st = SecretTree.DeserializeState(suite, r.ReadVector(1_048_576));
            if (st.LeafCount != TreeMath.PowerOfTwoLeaves(tree.LeafCount))
                throw new InvalidDataException("Persisted MLS secret tree does not match ratchet tree.");

            // Older snapshots kept keys on the local path even after a removal blanked or trimmed it.
            // The largest padded tree accepted by the snapshot's 4 MiB ratchet tree field has 2^22 leaves.
            const int maxSnapshotLeaves = 1 << 22;
            int ownNode = TreeMath.LeafToNode((int)ownLeaf);
            int[] possibleParentNodes = TreeMath.DirectPath((int)ownLeaf, maxSnapshotLeaves);
            uint rawNodeKeyCount = r.ReadUint32();
            if (rawNodeKeyCount > (uint)(possibleParentNodes.Length + 1) || rawNodeKeyCount > (uint)(r.Remaining / 5))
                throw new InvalidDataException("Invalid persisted MLS node key count.");
            int nodeKeyCount = (int)rawNodeKeyCount;
            nodeKeys = new Dictionary<int, byte[]>(nodeKeyCount);
            for (int i = 0; i < nodeKeyCount; i++)
            {
                uint rawNode = r.ReadUint32();
                if (rawNode > int.MaxValue || (rawNode != (uint)ownNode && !possibleParentNodes.Contains((int)rawNode)))
                    throw new InvalidDataException("Invalid persisted MLS node key index.");
                byte[] key = r.ReadVector(256).ToArray();
                if (!nodeKeys.TryAdd((int)rawNode, key))
                {
                    CryptographicOperations.ZeroMemory(key);
                    throw new InvalidDataException("Duplicate persisted MLS node key.");
                }
            }
            PruneStaleNodeKeys(tree, nodeKeys, ownLeaf);
            prunedNodeKeys = nodeKeys.Count != nodeKeyCount;

            var staged = new Dictionary<string, (uint, Proposal)>(StringComparer.Ordinal);
            if (r.Remaining > 0)
            {
                uint rawPropCount = r.ReadUint32();
                if (rawPropCount > (uint)(r.Remaining / 6))
                    throw new InvalidDataException("Invalid persisted MLS proposal count.");
                for (uint i = 0; i < rawPropCount; i++)
                {
                    string propRef = Convert.ToHexString(r.ReadVector(128));
                    uint senderLeaf = r.ReadUint32();
                    var pr = new TlsReader(r.ReadVector(65_536));
                    var prop = Proposal.ReadFrom(ref pr);
                    pr.EnsureConsumed();
                    staged[propRef] = (senderLeaf, prop);
                }
            }
            r.EnsureConsumed();

            var session = new MlsGroupSession(
                suite, policy, ctx, tree, ownLeaf, sigPriv, nodeKeys, initSec, interim,
                st, senderData, confKey, memKey, expSec, resPsk, auth, staged);
            succeeded = true;
            return session;
        }
        finally
        {
            if (!succeeded)
            {
                CryptographicOperations.ZeroMemory(sigPriv);
                CryptographicOperations.ZeroMemory(initSec);
                CryptographicOperations.ZeroMemory(interim);
                CryptographicOperations.ZeroMemory(senderData);
                CryptographicOperations.ZeroMemory(confKey);
                CryptographicOperations.ZeroMemory(memKey);
                CryptographicOperations.ZeroMemory(expSec);
                CryptographicOperations.ZeroMemory(resPsk);
                CryptographicOperations.ZeroMemory(auth);
                st?.Dispose();
                if (nodeKeys is not null)
                {
                    foreach (byte[] key in nodeKeys.Values)
                        CryptographicOperations.ZeroMemory(key);
                }
            }
        }
    }
}
