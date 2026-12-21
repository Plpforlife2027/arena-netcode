# The stats site: built with Node, then served as plain files by nginx.
FROM node:24-alpine AS build
WORKDIR /site
COPY package.json package-lock.json ./
RUN npm ci
COPY . .
# Where browsers find the web service. It's fixed when the site is built.
ARG VITE_API_URL=http://localhost:5080
RUN npm run build

# This nginx runs without root rights, on port 8080.
FROM nginxinc/nginx-unprivileged:stable-alpine
COPY --from=build /site/dist /usr/share/nginx/html
EXPOSE 8080
