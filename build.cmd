@echo off

pushd mydeploy
dotnet publish -p:PublishProfile=Properties\PublishProfiles\win-x64.pubxml
popd
