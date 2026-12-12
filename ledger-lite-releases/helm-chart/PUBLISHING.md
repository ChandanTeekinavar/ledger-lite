# Publishing: images, chart and Artifact Hub

Run from the repository root, after the pull request is merged (`git checkout main && git pull`).
`chandanteekinavar` must be lowercase in image and chart names.

## 1. Create a GitHub token

GitHub → **Settings** → **Developer settings** → **Personal access tokens** → **Tokens (classic)** →
**Generate new token (classic)**. Tick `write:packages` (it includes `read:packages`), set an expiry
and copy the token. Never commit it or paste it into a chat.

## 2. Log in

Both commands ask for a password: paste the token at the prompt.

```bash
docker login ghcr.io -u chandanteekinavar
helm registry login ghcr.io -u chandanteekinavar
```

## 3. Build and push the images (amd64 and arm64)

One-time setup on Arch (already done on this laptop):
`sudo pacman -S docker-buildx qemu-user-static qemu-user-static-binfmt && sudo systemctl restart systemd-binfmt`

```bash
scripts/publish-images.sh 0.1.0
```

## 4. Make the five image packages public

New packages are private. For each of `ledger-lite-api`, `ledger-lite-worker`, `ledger-lite-web`,
`ledger-lite-migrations` and `ledger-lite-report-cron`:
GitHub → your profile → **Packages** → the package → **Package settings** → **Danger Zone** →
**Change visibility** → **Public**.

## 5. Check that anyone can pull them

```bash
docker logout ghcr.io
docker buildx imagetools inspect ghcr.io/chandanteekinavar/ledger-lite-api:0.1.0   # lists amd64 and arm64
docker login ghcr.io -u chandanteekinavar
```

## 6. Package and push the chart

```bash
helm lint --strict ledger-lite-releases/helm-chart
helm package ledger-lite-releases/helm-chart --destination /tmp/charts
helm push /tmp/charts/ledger-lite-0.1.0.tgz oci://ghcr.io/chandanteekinavar/charts
```

Then make the package `charts/ledger-lite` public, as in step 4.

## 7. Install from the registry, as a user would

```bash
helm registry logout ghcr.io
helm show chart oci://ghcr.io/chandanteekinavar/charts/ledger-lite --version 0.1.0
helm install ledger-lite oci://ghcr.io/chandanteekinavar/charts/ledger-lite --version 0.1.0 \
  -n ledgerlite-check --create-namespace --wait --wait-for-jobs --kube-context <context>
helm test ledger-lite -n ledgerlite-check --logs --kube-context <context>
```

Uninstall it afterwards (see "Passwords, upgrades and removal" in the chart README).

## 8. List the chart on Artifact Hub

1. Sign in at <https://artifacthub.io> (you can use GitHub).
2. Your avatar → **Control Panel** → **Repositories** → **Add**.
3. Kind: **Helm charts**. Name: `ledger-lite`.
   URL: `oci://ghcr.io/chandanteekinavar/charts/ledger-lite`
4. Save. Indexing can take up to about 30 minutes.

Artifact Hub only indexes the chart; it stays on GHCR.

## 9. Optional: "Verified publisher" badge

1. Copy the repository ID from the Artifact Hub Control Panel into
   `ledger-lite-releases/helm-chart/artifacthub-repo.yml`, with an email you are happy to publish.
2. Push it with [oras](https://oras.land) (`oras login ghcr.io -u chandanteekinavar` first):

```bash
cd ledger-lite-releases/helm-chart
oras push ghcr.io/chandanteekinavar/charts/ledger-lite:artifacthub.io \
  --config /dev/null:application/vnd.cncf.artifacthub.config.v1+yaml \
  artifacthub-repo.yml:application/vnd.cncf.artifacthub.repository-metadata.layer.v1.yaml
```

## Releasing a new version

Change `version` (and `appVersion` and the image list in `annotations`, if the application changed) in
`Chart.yaml`, then repeat steps 3 and 6. Never overwrite a published version. Artifact Hub picks
new versions up by itself.
