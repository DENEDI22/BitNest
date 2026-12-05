FROM nginx:alpine
COPY index.html main.js admin.html admin.js links.html links.js style.css /usr/share/nginx/html/
COPY fonts/ /usr/share/nginx/html/fonts/
COPY nginx.conf /etc/nginx/conf.d/default.conf
EXPOSE 80
